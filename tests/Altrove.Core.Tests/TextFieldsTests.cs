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
}
