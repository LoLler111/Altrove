using Altrove.Core.Input;

namespace Altrove.Core.Tests;

public class TextFieldsTests
{
    [Theory]
    [InlineData(TextFields.Edit, null, "Edit", true, true)] // classic text box
    [InlineData(TextFields.Edit, false, "", true, true)] // a browser's input
    [InlineData(TextFields.Edit, true, "", true, false)] // read-only
    [InlineData(TextFields.Edit, null, "Edit", false, false)] // disabled
    [InlineData(TextFields.Document, true, "Chrome_RenderWidgetHostHWND", true, false)] // the web page itself
    [InlineData(TextFields.Document, false, "", true, true)] // an editable document
    [InlineData(TextFields.Document, null, "RichEditD2DPT", true, true)] // Notepad
    [InlineData(TextFields.Document, null, "_WwG", true, true)] // Word
    [InlineData(TextFields.Document, null, "", true, false)]
    [InlineData(TextFields.ComboBox, false, "", true, true)] // editable combo box
    [InlineData(TextFields.ComboBox, null, "", true, false)] // drop-down list only
    [InlineData(TextFields.DataItem, false, "", true, true)] // spreadsheet cell
    [InlineData(50000, false, "", true, false)] // a button, even with a value
    public void Only_fields_that_take_text_count(int controlType, bool? readOnly, string className, bool enabled, bool editable) =>
        Assert.Equal(editable, TextFields.IsEditable(controlType, readOnly, className, enabled));

    [Theory]
    [InlineData(true, "notepad", false, true)]
    [InlineData(false, "notepad", true, false)]        // a text cursor over a page's text is not a field
    [InlineData(false, "vmconnect", true, true)]       // Hyper-V: the VM shows the text cursor over its field
    [InlineData(false, "vmconnect", false, false)]     // a button inside the VM
    [InlineData(false, "MSTSC.EXE", true, true)]
    [InlineData(false, "msrdc", true, true)]
    [InlineData(false, null, true, false)]
    public void Inside_a_virtual_machine_the_text_cursor_tells(bool editable, string? process, bool textCursor, bool takesText) =>
        Assert.Equal(takesText, TextFields.TakesText(editable, process, textCursor));
}
