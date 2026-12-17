using System;

namespace MovieTime.Core.Playback;

/// <summary>
/// Maps a pointer's position inside a mini-player window to a window action: dragging the window when the
/// pointer is over the video, or resizing from a window edge or corner.
/// </summary>
/// <remarks>
/// Pure value logic, so the hit regions can be verified without a native window. The grabbed edge is
/// split half-and-half with the interior: a corner always resizes on both axes, and the midpoints of the
/// sides resize on the axis they belong to.
/// </remarks>
public static class MiniPlayerHitTester
{
    /// <summary>Width of the resize border along each window edge, in DIPs.</summary>
    public const double ResizeBorderThickness = 10.0;

    /// <summary>Size of the square corner regions, in DIPs. Larger than the border so corners are easy to hit.</summary>
    public const double ResizeCornerSize = 20.0;

    /// <summary>
    /// Determines which window edge, if any, the pointer at (<paramref name="x"/>, <paramref name="y"/>)
    /// grabs for a <paramref name="width"/> by <paramref name="height"/> mini player.
    /// Returns <see cref="MiniPlayerResizeEdge.None"/> over the interior, where the window is dragged or a
    /// control is used.
    /// </summary>
    public static MiniPlayerResizeEdge HitTest(double x, double y, double width, double height)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || width <= 0 || height <= 0)
        {
            return MiniPlayerResizeEdge.None;
        }

        // A window smaller than the corner regions would otherwise be entirely resize border.
        var border = Math.Min(ResizeBorderThickness, Math.Min(width, height) / 4.0);
        var corner = Math.Min(ResizeCornerSize, Math.Min(width, height) / 2.0);

        var isLeft = x <= border;
        var isRight = x >= width - border;
        var isTop = y <= border;
        var isBottom = y >= height - border;

        var isCornerLeft = x <= corner;
        var isCornerRight = x >= width - corner;
        var isCornerTop = y <= corner;
        var isCornerBottom = y >= height - corner;

        // Corners win over edges, so a corner drag can change both dimensions.
        if (isCornerLeft && isCornerTop) return MiniPlayerResizeEdge.TopLeft;
        if (isCornerRight && isCornerTop) return MiniPlayerResizeEdge.TopRight;
        if (isCornerLeft && isCornerBottom) return MiniPlayerResizeEdge.BottomLeft;
        if (isCornerRight && isCornerBottom) return MiniPlayerResizeEdge.BottomRight;

        if (isLeft) return MiniPlayerResizeEdge.Left;
        if (isRight) return MiniPlayerResizeEdge.Right;
        if (isTop) return MiniPlayerResizeEdge.Top;
        if (isBottom) return MiniPlayerResizeEdge.Bottom;

        return MiniPlayerResizeEdge.None;
    }

    /// <summary>
    /// The pointer cursor shown over each region. Kept as a simple name so the mapping is testable and the
    /// view supplies the actual cursor.
    /// </summary>
    public static string GetCursorName(MiniPlayerResizeEdge edge) => edge switch
    {
        MiniPlayerResizeEdge.Left or MiniPlayerResizeEdge.Right => "SizeWestEast",
        MiniPlayerResizeEdge.Top or MiniPlayerResizeEdge.Bottom => "SizeNorthSouth",
        MiniPlayerResizeEdge.TopLeft or MiniPlayerResizeEdge.BottomRight => "SizeNorthwestSoutheast",
        MiniPlayerResizeEdge.TopRight or MiniPlayerResizeEdge.BottomLeft => "SizeNortheastSouthwest",
        _ => "Arrow"
    };
}