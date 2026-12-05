using Altrove.Core.Protocol;

namespace Altrove.Core.Input;

/// <summary>
/// Who draws the pointer for a receiver with <see cref="Features.Cursor"/>. The receiver draws it over a video it cannot
/// read back, so it cannot invert what is under it: a pointer that inverts the screen (the text cursor, some black and
/// white cursors) goes in the picture, drawn by Windows, and the receiver is told it is hidden. Every other pointer is
/// left out of the picture and drawn by the receiver.
/// </summary>
public static class CursorRoute
{
    public static (CursorMessage Message, bool InImage) For(CursorMessage message, bool shapeInverts) =>
        shapeInverts && message.Visible ? (message with { Visible = false }, true) : (message, false);
}
