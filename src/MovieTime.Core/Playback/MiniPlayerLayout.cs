using System;

namespace MovieTime.Core.Playback;

/// <summary>
/// A window rectangle in device-independent pixels, used for the Floating Mini Player.
/// </summary>
public readonly record struct MiniPlayerBounds(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;

    public int Bottom => Y + Height;

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static MiniPlayerBounds Empty => new(0, 0, 0, 0);
}

/// <summary>
/// The window edge a mini-player resize is being dragged from.
/// </summary>
public enum MiniPlayerResizeEdge
{
    None = 0,
    Left,
    Right,
    Top,
    TopLeft,
    TopRight,
    Bottom,
    BottomLeft,
    BottomRight
}

/// <summary>
/// Pure geometry for the Floating Mini Player: aspect-preserving sizing, minimum and maximum
/// dimensions, and sensible placement inside a monitor work area.
/// </summary>
/// <remarks>
/// Every member is a side-effect-free calculation over plain values, so the mini player's window
/// behaviour can be verified without creating a native window.
/// </remarks>
public static class MiniPlayerLayout
{
    /// <summary>
    /// Default mini-player width: one third of the previous 960-DIP default, so the floating player
    /// opens compact (320x180 for a 16:9 video) instead of taking a large part of the screen.
    /// </summary>
    public const int DefaultWidth = 320;

    /// <summary>Smallest practical mini-player width; the four-button HUD still fits at this size.</summary>
    public const int MinimumWidth = 160;

    /// <summary>Smallest practical mini-player height.</summary>
    public const int MinimumHeight = 90;

    /// <summary>Largest mini-player width, so it always reads as a floating window, not a player.</summary>
    public const int MaximumWidth = 960;

    /// <summary>Largest mini-player height, one third of the previous 720-DIP maximum.</summary>
    public const int MaximumHeight = 540;

    /// <summary>Aspect ratio used when the playing video's own aspect ratio is not known.</summary>
    public const double DefaultAspectRatio = 16.0 / 9.0;

    /// <summary>Width of the smallest sliver of the window kept inside the work area when it is moved off-screen.</summary>
    public const int MinimumVisibleExtent = 48;

    /// <summary>Gap between the mini player and the work area's edges when it is first placed.</summary>
    public const int DefaultMargin = 24;

    /// <summary>
    /// Returns a usable aspect ratio. Non-finite and nonsensical values fall back to
    /// <see cref="DefaultAspectRatio"/>; extreme but valid values are bounded so a window can
    /// always be laid out.
    /// </summary>
    public static double SanitizeAspectRatio(double aspectRatio)
    {
        if (!double.IsFinite(aspectRatio) || aspectRatio <= 0)
        {
            return DefaultAspectRatio;
        }

        return Math.Clamp(aspectRatio, 0.25, 4.0);
    }

    /// <summary>
    /// Converts a video pixel size into an aspect ratio, falling back when either dimension is unknown.
    /// </summary>
    public static double GetAspectRatio(int? videoWidth, int? videoHeight)
    {
        if (videoWidth is not > 0 || videoHeight is not > 0)
        {
            return DefaultAspectRatio;
        }

        return SanitizeAspectRatio(videoWidth.Value / (double)videoHeight.Value);
    }

    /// <summary>
    /// Fits a requested window size to the video's aspect ratio inside the mini player's minimum and
    /// maximum dimensions. The requested width drives the result; the height is derived from the
    /// aspect ratio and the width is re-derived when the height hits a limit.
    /// </summary>
    /// <remarks>
    /// For an extremely tall aspect ratio (for example a portrait 1:4 video) the width may end up
    /// below <see cref="MinimumWidth"/>: the video's aspect ratio is authoritative, and the alternative
    /// would be a window that does not match the picture at all. Height always stays within limits.
    /// </remarks>
    public static MiniPlayerBounds FitToAspect(int requestedWidth, int requestedHeight, double aspectRatio)
    {
        var aspect = SanitizeAspectRatio(aspectRatio);

        // Width drives the fit, so dragging the left or right edge feels direct. A requested width of
        // zero (a fresh placement) uses the height instead, so callers can seed either dimension.
        var seedWidth = requestedWidth > 0
            ? requestedWidth
            : (int)Math.Round(Math.Max(0, requestedHeight) * aspect);

        var width = Math.Clamp(seedWidth, MinimumWidth, MaximumWidth);
        var height = HeightForWidth(width, aspect);

        if (height > MaximumHeight)
        {
            height = MaximumHeight;
            width = (int)Math.Round(height * aspect);
        }
        else if (height < MinimumHeight)
        {
            height = MinimumHeight;
            var widened = (int)Math.Round(height * aspect);
            if (HeightForWidth(widened, aspect) <= MaximumHeight)
            {
                width = widened;
            }
            else
            {
                width = (int)Math.Round(height * aspect);
            }
        }

        // A width still below the minimum is only possible for very tall aspect ratios, where raising it
        // would push the height past its own limit. Height is the constraint that binds there.
        if (width < MinimumWidth && HeightForWidth(MinimumWidth, aspect) <= MaximumHeight)
        {
            width = MinimumWidth;
        }

        width = Math.Clamp(width, 1, MaximumWidth);
        height = Math.Clamp(HeightForWidth(width, aspect), 1, MaximumHeight);

        return new MiniPlayerBounds(0, 0, width, height);
    }

    /// <summary>
    /// Re-fits <paramref name="bounds"/> after a resize, keeping its top-left corner so the window grows
    /// away from where the user grabbed it.
    /// </summary>
    public static MiniPlayerBounds ResizeToAspect(MiniPlayerBounds bounds, double aspectRatio)
    {
        var fitted = FitToAspect(bounds.Width, bounds.Height, aspectRatio);
        return fitted with { X = bounds.X, Y = bounds.Y };
    }

    /// <summary>
    /// Applies a resize drag that started from <paramref name="edge"/> on <paramref name="startBounds"/>.
    /// The moving edge follows the pointer and the opposite edge stays put; the other axis is derived
    /// from the video's aspect ratio, so the picture is never stretched.
    /// </summary>
    /// <param name="startBounds">The window rectangle when the drag began.</param>
    /// <param name="edge">Which edge (or corner) is being dragged.</param>
    /// <param name="widthDelta">Horizontal distance the pointer travelled since the drag began.</param>
    /// <param name="heightDelta">Vertical distance the pointer travelled since the drag began.</param>
    /// <param name="aspectRatio">The playing video's aspect ratio.</param>
    public static MiniPlayerBounds ApplyResize(
        MiniPlayerBounds startBounds,
        MiniPlayerResizeEdge edge,
        int widthDelta,
        int heightDelta,
        double aspectRatio)
    {
        if (edge == MiniPlayerResizeEdge.None || startBounds.IsEmpty)
        {
            return startBounds;
        }

        var aspect = SanitizeAspectRatio(aspectRatio);

        // A horizontal drag on a top or bottom edge, or a vertical drag on a left or right edge, still
        // resizes: the dominant component of the pointer travel drives the new size.
        var horizontalDrive = edge is MiniPlayerResizeEdge.Right or MiniPlayerResizeEdge.TopRight or MiniPlayerResizeEdge.BottomRight
            ? widthDelta
            : edge is MiniPlayerResizeEdge.Left or MiniPlayerResizeEdge.TopLeft or MiniPlayerResizeEdge.BottomLeft
                ? -widthDelta
                : 0;

        var verticalDrive = edge is MiniPlayerResizeEdge.Top or MiniPlayerResizeEdge.TopLeft or MiniPlayerResizeEdge.TopRight
            ? -heightDelta
            : edge is MiniPlayerResizeEdge.Bottom or MiniPlayerResizeEdge.BottomLeft or MiniPlayerResizeEdge.BottomRight
                ? heightDelta
                : 0;

        int requestedWidth;
        if (horizontalDrive != 0 && verticalDrive != 0)
        {
            // A corner drag: whichever axis the pointer moved further decides the size.
            requestedWidth = Math.Abs((double)horizontalDrive) >= Math.Abs((double)verticalDrive)
                ? startBounds.Width + horizontalDrive
                : (int)Math.Round((startBounds.Height + verticalDrive) * aspect);
        }
        else if (horizontalDrive != 0)
        {
            requestedWidth = startBounds.Width + horizontalDrive;
        }
        else if (verticalDrive != 0)
        {
            requestedWidth = (int)Math.Round((startBounds.Height + verticalDrive) * aspect);
        }
        else
        {
            return startBounds;
        }

        var fitted = FitToAspect(requestedWidth, 0, aspect);

        // Anchor the edge the user is not holding, so the window grows from the opposite corner.
        var x = edge is MiniPlayerResizeEdge.Left or MiniPlayerResizeEdge.TopLeft or MiniPlayerResizeEdge.BottomLeft
            ? startBounds.X + startBounds.Width - fitted.Width
            : startBounds.X;

        var y = edge is MiniPlayerResizeEdge.Top or MiniPlayerResizeEdge.TopLeft or MiniPlayerResizeEdge.TopRight
            ? startBounds.Y + startBounds.Height - fitted.Height
            : startBounds.Y;

        return fitted with { X = x, Y = y };
    }

    /// <summary>
    /// The mini player's first position: compact (one third of the previous default size), inset from
    /// the bottom-right corner of the work area, above the taskbar, where it obstructs the least. It
    /// only shrinks below the default on a work area too small to hold it.
    /// </summary>
    public static MiniPlayerBounds DefaultBounds(MiniPlayerBounds workArea, double aspectRatio)
    {
        var aspect = SanitizeAspectRatio(aspectRatio);
        if (workArea.IsEmpty)
        {
            return FitToAspect(DefaultWidth, 0, aspect);
        }

        var availableWidth = Math.Max(MinimumVisibleExtent, workArea.Width - (DefaultMargin * 2));
        var availableHeight = Math.Max(MinimumVisibleExtent, workArea.Height - (DefaultMargin * 2));
        var seedWidth = Math.Min(Math.Min(DefaultWidth, MaximumWidth), availableWidth);

        var size = FitToAspect(seedWidth, 0, aspect);
        if (size.Height > availableHeight)
        {
            var shrunk = FitToAspect((int)Math.Round(availableHeight * aspect), 0, aspect);
            if (shrunk.Height <= availableHeight)
            {
                size = shrunk;
            }
        }

        var x = workArea.Right - size.Width - DefaultMargin;
        var y = workArea.Bottom - size.Height - DefaultMargin;

        return ClampToWorkArea(size with { X = x, Y = y }, workArea);
    }

    /// <summary>
    /// Keeps a mini player reachable: its top edge always stays inside the work area, and at least
    /// <see cref="MinimumVisibleExtent"/> of its width stays on screen, so the window can always be
    /// grabbed again after a drag towards or across a monitor edge.
    /// </summary>
    public static MiniPlayerBounds ClampToWorkArea(MiniPlayerBounds bounds, MiniPlayerBounds workArea)
    {
        if (bounds.IsEmpty)
        {
            return bounds;
        }

        if (workArea.IsEmpty)
        {
            return bounds;
        }

        var width = Math.Min(bounds.Width, workArea.Width);
        var height = Math.Min(bounds.Height, workArea.Height);
        var visible = Math.Min(MinimumVisibleExtent, Math.Min(width, height));

        var minimumX = workArea.X - width + visible;
        var maximumX = workArea.Right - visible;
        var x = minimumX > maximumX ? workArea.X : Math.Clamp(bounds.X, minimumX, maximumX);

        var minimumY = workArea.Y;
        var maximumY = workArea.Bottom - visible;
        var y = minimumY > maximumY ? workArea.Y : Math.Clamp(bounds.Y, minimumY, maximumY);

        return new MiniPlayerBounds(x, y, width, height);
    }

    /// <summary>
    /// Chooses the work area that holds most of <paramref name="bounds"/>, so a window dragged across
    /// monitors is clamped to the monitor it mostly lives on. Ties keep the first candidate.
    /// </summary>
    public static MiniPlayerBounds SelectWorkArea(MiniPlayerBounds bounds, ReadOnlySpan<MiniPlayerBounds> workAreas)
    {
        if (workAreas.Length == 0)
        {
            return MiniPlayerBounds.Empty;
        }

        var best = workAreas[0];
        long bestOverlap = OverlapArea(bounds, best);

        for (var index = 1; index < workAreas.Length; index++)
        {
            var candidate = workAreas[index];
            var overlap = OverlapArea(bounds, candidate);
            if (overlap > bestOverlap)
            {
                best = candidate;
                bestOverlap = overlap;
            }
        }

        return best;
    }

    /// <summary>
    /// Decides whether a saved mini-player position is still usable on <paramref name="workArea"/>. A monitor
    /// being removed, a display being rearranged or a resolution change leaves the saved position less than
    /// half on screen, and the default position is used instead; a saved position that is still mostly on
    /// screen is kept (and nudged back inside if it is only slightly over an edge).
    /// </summary>
    public static MiniPlayerBounds RestoreOrDefault(MiniPlayerBounds? saved, MiniPlayerBounds workArea, double aspectRatio)
    {
        if (saved is not { } candidate || candidate.IsEmpty)
        {
            return DefaultBounds(workArea, aspectRatio);
        }

        if (!workArea.IsEmpty)
        {
            var windowArea = (long)candidate.Width * candidate.Height;
            var visible = OverlapArea(candidate, workArea);
            if (visible < Math.Max(1, windowArea / 2))
            {
                // The monitor the window was placed on is gone or the arrangement changed, so it goes to the
                // default corner rather than being pinned against an edge of a different screen.
                return DefaultBounds(workArea, aspectRatio);
            }

            return ResizeToAspect(ClampToWorkArea(candidate, workArea), aspectRatio);
        }

        return ResizeToAspect(candidate, aspectRatio);
    }

    private static int HeightForWidth(int width, double aspectRatio) =>
        Math.Max(1, (int)Math.Round(Math.Max(1, width) / aspectRatio));

    private static long OverlapArea(MiniPlayerBounds left, MiniPlayerBounds right)
    {
        if (left.IsEmpty || right.IsEmpty)
        {
            return 0;
        }

        var overlapWidth = (long)Math.Min(left.Right, right.Right) - Math.Max(left.X, right.X);
        var overlapHeight = (long)Math.Min(left.Bottom, right.Bottom) - Math.Max(left.Y, right.Y);

        return overlapWidth <= 0 || overlapHeight <= 0 ? 0 : overlapWidth * overlapHeight;
    }
}