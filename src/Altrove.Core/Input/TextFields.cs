namespace Altrove.Core.Input;

/// <summary>
/// Whether a focused UI Automation element takes typed text: the receiver opens its keyboard for these. Read-only
/// fields do not count, nor a web page itself (a document whose value, the address, is read-only).
/// A virtual machine or remote desktop window (Hyper-V's enhanced session, Remote Desktop) is one picture for UI
/// Automation: what has the focus inside it cannot be read, so there the pointer tells instead (the text cursor over it).
/// </summary>
public static class TextFields
{
    // UI Automation control type ids (UIA_*ControlTypeId).
    public const int ComboBox = 50003;
    public const int Edit = 50004;
    public const int DataItem = 50029;
    public const int Document = 50030;

    /// <param name="controlType">The element's control type id.</param>
    /// <param name="valueReadOnly">ValuePattern.IsReadOnly, or null when the element has no value pattern.</param>
    /// <param name="className">The element's class name (Win32 window class for classic controls).</param>
    /// <param name="enabled">The element is enabled.</param>
    public static bool IsEditable(int controlType, bool? valueReadOnly, string? className, bool enabled)
    {
        if (!enabled)
            return false;
        if (controlType is Edit or Document or ComboBox or DataItem && valueReadOnly is { } readOnly)
            return !readOnly; // a spreadsheet cell or an editable combo box counts too
        return controlType switch
        {
            Edit => true,
            // Rich text editors without a value pattern: Notepad, WordPad, Word.
            Document => className is { } name && (name.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase) || name == "_WwG"),
            _ => false,
        };
    }

    // Processes whose window shows another computer's screen (lower case, without .exe).
    private static readonly HashSet<string> RemoteScreens = new(StringComparer.OrdinalIgnoreCase)
    {
        "vmconnect",    // Hyper-V
        "mstsc",        // Remote Desktop Connection
        "msrdc",        // Remote Desktop client of Windows App / Azure Virtual Desktop
        "virtualboxvm", // VirtualBox
        "vmware",       // VMware Workstation
        "vmplayer",     // VMware Player
    };

    /// <summary>The process shows another computer's screen, whose fields UI Automation cannot see.</summary>
    public static bool IsRemoteScreen(string? processName) =>
        processName is { Length: > 0 } name && RemoteScreens.Contains(name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name);

    /// <summary>
    /// The tap landed in a text field: an editable element, or, in a remote screen, the text cursor shown over it
    /// (the other computer shows it over its text fields).
    /// </summary>
    /// <param name="textCursorOver">The pointer is the text cursor and its hotspot is over the focused element.</param>
    public static bool TakesText(bool editable, string? processName, bool textCursorOver) =>
        editable || IsRemoteScreen(processName) && textCursorOver;
}
