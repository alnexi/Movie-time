using System.Collections.Generic;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace MovieTime.App.Views;

/// <summary>
/// A panel that can show a resize cursor over the parts of itself that grab a window edge. WinUI 3
/// exposes the cursor setter as a protected member, so this small subclass passes it through for the
/// Floating Mini Player's root panel.
/// </summary>
public sealed class CursorGrid : Grid
{
    private readonly Dictionary<InputSystemCursorShape, InputCursor> _cursors = new();

    public void SetCursorShape(InputSystemCursorShape? shape)
    {
        try
        {
            if (shape is not { } value)
            {
                ProtectedCursor = null;
                return;
            }

            if (!_cursors.TryGetValue(value, out var cursor))
            {
                cursor = InputSystemCursor.Create(value);
                _cursors[value] = cursor;
            }

            if (!ReferenceEquals(ProtectedCursor, cursor))
            {
                ProtectedCursor = cursor;
            }
        }
        catch
        {
            // The cursor is a courtesy; the pointer interaction itself is unaffected.
        }
    }
}
