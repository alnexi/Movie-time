using System;
using System.Threading.Tasks;

namespace MovieTime.Core.Theme;

/// <summary>
/// Service contract for persisting and restoring theme preferences under %LocalAppData%\MovieTime\Config.
/// </summary>
public interface IThemeSettingsService
{
    /// <summary>
    /// Gets the current active theme settings.
    /// </summary>
    ThemeSettings CurrentSettings { get; }

    /// <summary>
    /// Event raised whenever theme settings are modified or restored.
    /// </summary>
    event Action<ThemeSettings>? SettingsChanged;

    /// <summary>
    /// Loads settings from disk, creating default settings if missing.
    /// </summary>
    Task<ThemeSettings> LoadSettingsAsync();

    /// <summary>
    /// Saves the specified settings to disk asynchronously.
    /// </summary>
    Task SaveSettingsAsync(ThemeSettings settings);

    /// <summary>
    /// Updates and persists the theme slider value with bounds clamping to [0.0, 1.0].
    /// </summary>
    Task UpdateThemeValueAsync(double value);

    /// <summary>
    /// Updates and persists the reduced-motion preference.
    /// </summary>
    Task UpdateReducedMotionAsync(bool reducedMotion);

    /// <summary>
    /// Updates and persists the ambient animation preference.
    /// </summary>
    Task UpdateAmbientAnimationAsync(bool ambientEnabled);

    /// <summary>
    /// Updates and persists the video player HUD appearance preference.
    /// </summary>
    Task UpdatePlayerHudAppearanceAsync(PlayerHudAppearance appearance);

    /// <summary>
    /// Updates and persists the video player HUD style preference independently of the appearance.
    /// </summary>
    Task UpdatePlayerHudStyleAsync(PlayerHudStyle style);

    /// <summary>
    /// Updates and persists the Minimal player HUD size percentage.
    /// </summary>
    Task UpdatePlayerHudSizeAsync(int sizePercent);

    /// <summary>
    /// Updates and persists whether the Floating Mini Player stays above other application windows.
    /// </summary>
    Task UpdateMiniPlayerAlwaysOnTopAsync(bool alwaysOnTop);

    /// <summary>
    /// Flushes any pending debounced disk writes immediately.
    /// </summary>
    Task FlushPendingSavesAsync();
}
