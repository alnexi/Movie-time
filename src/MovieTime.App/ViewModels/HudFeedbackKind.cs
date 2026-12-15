namespace MovieTime.App.ViewModels;

/// <summary>
/// Identifies which keyboard adjustment the compact HUD feedback indicator is currently reporting.
/// Volume, forward seek and backward seek share one indicator so repeated input updates a single
/// element instead of stacking overlapping notifications.
/// </summary>
public enum HudFeedbackKind
{
    /// <summary>Volume change, showing the resulting level in percent.</summary>
    Volume = 0,

    /// <summary>Forward seek, showing the seconds skipped with a leading "+".</summary>
    SeekForward = 1,

    /// <summary>Backward seek, showing the seconds skipped with a leading "-".</summary>
    SeekBackward = 2,

    /// <summary>Playback speed change, showing the resulting rate.</summary>
    Speed = 3
}
