namespace Altrove.Core.Input;

/// <summary>
/// Whether a focused UI Automation element takes typed text: the receiver opens its keyboard for these. Read-only
/// fields do not count, nor a web page itself (a document whose value, the address, is read-only).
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
}
