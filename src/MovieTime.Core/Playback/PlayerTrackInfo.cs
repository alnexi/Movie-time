namespace MovieTime.Core.Playback;

/// <summary>
/// Represents metadata for an audio or subtitle track discovered in a media file.
/// </summary>
public record PlayerTrackInfo(int Id, string Name, string Language, bool IsSelected)
{
    /// <summary>
    /// Opacity of the row's selection dot: fully visible for the active track, faint for the others.
    /// Exposed as a value so the HUD menus can bind it directly without an extra converter.
    /// </summary>
    public double SelectedDotOpacity => IsSelected ? 1.0 : 0.28;

    /// <summary>
    /// Opacity cue for the row label: brighter for the active track, quieter for the others.
    /// </summary>
    public double SelectedLabelOpacity => IsSelected ? 1.0 : 0.82;

    /// <summary>
    /// Optional short language label for the row. Hides placeholder values so the menu stays compact.
    /// </summary>
    public string LanguageLabel =>
        string.IsNullOrWhiteSpace(Language) ||
        Language.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
        Language.Equals("None", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : Language;
}
