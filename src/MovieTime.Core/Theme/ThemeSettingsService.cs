using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.Core.Services;

namespace MovieTime.Core.Theme;

/// <summary>
/// Standard implementation of <see cref="IThemeSettingsService"/> persisting JSON configuration to %LocalAppData%\MovieTime\Config\theme_settings.json.
/// </summary>
public sealed class ThemeSettingsService : IThemeSettingsService
{
    private readonly IStoragePathService _storagePathService;
    private readonly ILogger<ThemeSettingsService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly object _timerLock = new();
    private Timer? _debounceTimer;
    private const int DebounceDelayMs = 300;
    private ThemeSettings _currentSettings = new();
    private bool _isLoaded;

    public ThemeSettings CurrentSettings => _currentSettings;

    public event Action<ThemeSettings>? SettingsChanged;

    private string SettingsFilePath => Path.Combine(_storagePathService.ConfigDirectory, "theme_settings.json");

    public ThemeSettingsService(
        IStoragePathService storagePathService,
        ILogger<ThemeSettingsService>? logger = null)
    {
        _storagePathService = storagePathService ?? throw new ArgumentNullException(nameof(storagePathService));
        _logger = logger ?? NullLogger<ThemeSettingsService>.Instance;
    }

    public async Task<ThemeSettings> LoadSettingsAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_isLoaded)
            {
                return _currentSettings;
            }

            var path = SettingsFilePath;
            if (File.Exists(path))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                    var deserialized = JsonSerializer.Deserialize<ThemeSettings>(json);
                    if (deserialized != null)
                    {
                        deserialized.ThemeValue = Math.Clamp(deserialized.ThemeValue, 0.0, 1.0);
                        deserialized.PlayerHudAppearance = PlayerHudAppearanceHelper.Sanitize(deserialized.PlayerHudAppearance);
                        deserialized.PlayerHudStyle = PlayerHudStyleHelper.Sanitize(deserialized.PlayerHudStyle);
                        deserialized.PlayerHudSizePercent = PlayerHudSizeHelper.Sanitize(deserialized.PlayerHudSizePercent);
                        _currentSettings = deserialized;
                        _logger.LogInformation("Loaded ThemeSettings: ThemeValue={ThemeValue:F2}, ReducedMotion={ReducedMotion}, PlayerHudAppearance={HudAppearance}, PlayerHudStyle={HudStyle}, PlayerHudSizePercent={HudSizePercent}",
                            _currentSettings.ThemeValue, _currentSettings.ReducedMotion, _currentSettings.PlayerHudAppearance, _currentSettings.PlayerHudStyle, _currentSettings.PlayerHudSizePercent);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to deserialize ThemeSettings from {Path}. Using defaults.", path);
                    _currentSettings = new ThemeSettings();
                }
            }
            else
            {
                _currentSettings = new ThemeSettings();
                await SaveInternalAsync(_currentSettings).ConfigureAwait(false);
            }

            _isLoaded = true;
            SettingsChanged?.Invoke(_currentSettings);
            return _currentSettings;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SaveSettingsAsync(ThemeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_timerLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            settings.ThemeValue = Math.Clamp(settings.ThemeValue, 0.0, 1.0);
            settings.PlayerHudAppearance = PlayerHudAppearanceHelper.Sanitize(settings.PlayerHudAppearance);
            settings.PlayerHudStyle = PlayerHudStyleHelper.Sanitize(settings.PlayerHudStyle);
            settings.PlayerHudSizePercent = PlayerHudSizeHelper.Sanitize(settings.PlayerHudSizePercent);
            _currentSettings = settings;
            _isLoaded = true;
            await SaveInternalAsync(_currentSettings).ConfigureAwait(false);
            SettingsChanged?.Invoke(_currentSettings);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task UpdateThemeValueAsync(double value)
    {
        ThemeSettings? toNotify = null;
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var clamped = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(_currentSettings.ThemeValue - clamped) > 0.0001)
            {
                _currentSettings.ThemeValue = clamped;
                toNotify = _currentSettings;
                ScheduleDebouncedSave();
            }
        }
        finally
        {
            _lock.Release();
        }

        if (toNotify != null)
        {
            SettingsChanged?.Invoke(toNotify);
        }
    }

    private void ScheduleDebouncedSave()
    {
        lock (_timerLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(async _ =>
            {
                try
                {
                    await FlushPendingSavesAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error executing debounced ThemeSettings disk write.");
                }
            }, null, DebounceDelayMs, Timeout.Infinite);
        }
    }

    public async Task FlushPendingSavesAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            await SaveInternalAsync(_currentSettings).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task UpdateReducedMotionAsync(bool reducedMotion)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_currentSettings.ReducedMotion != reducedMotion)
            {
                _currentSettings.ReducedMotion = reducedMotion;
                await SaveInternalAsync(_currentSettings).ConfigureAwait(false);
                SettingsChanged?.Invoke(_currentSettings);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task UpdateAmbientAnimationAsync(bool ambientEnabled)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_currentSettings.AmbientAnimationEnabled != ambientEnabled)
            {
                _currentSettings.AmbientAnimationEnabled = ambientEnabled;
                await SaveInternalAsync(_currentSettings).ConfigureAwait(false);
                SettingsChanged?.Invoke(_currentSettings);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task UpdatePlayerHudAppearanceAsync(PlayerHudAppearance appearance)
    {
        var sanitized = PlayerHudAppearanceHelper.Sanitize(appearance);
        ThemeSettings? toNotify = null;

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_isLoaded)
            {
                var path = SettingsFilePath;
                if (File.Exists(path))
                {
                    try
                    {
                        var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                        var deserialized = JsonSerializer.Deserialize<ThemeSettings>(json);
                        if (deserialized != null)
                        {
                            deserialized.ThemeValue = Math.Clamp(deserialized.ThemeValue, 0.0, 1.0);
                            deserialized.PlayerHudAppearance = PlayerHudAppearanceHelper.Sanitize(deserialized.PlayerHudAppearance);
                            deserialized.PlayerHudStyle = PlayerHudStyleHelper.Sanitize(deserialized.PlayerHudStyle);
                            deserialized.PlayerHudSizePercent = PlayerHudSizeHelper.Sanitize(deserialized.PlayerHudSizePercent);
                            _currentSettings = deserialized;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to deserialize ThemeSettings from {Path} during HUD appearance update.", path);
                        _currentSettings = new ThemeSettings();
                    }
                }

                _isLoaded = true;
            }

            if (_currentSettings.PlayerHudAppearance != sanitized || !File.Exists(SettingsFilePath))
            {
                _currentSettings.PlayerHudAppearance = sanitized;
                await SaveInternalAsync(_currentSettings).ConfigureAwait(false);
                toNotify = _currentSettings;
            }
        }
        finally
        {
            _lock.Release();
        }

        if (toNotify != null)
        {
            SettingsChanged?.Invoke(toNotify);
        }
    }

    public async Task UpdatePlayerHudStyleAsync(PlayerHudStyle style)
    {
        var sanitized = PlayerHudStyleHelper.Sanitize(style);
        ThemeSettings? toNotify = null;

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_isLoaded)
            {
                var path = SettingsFilePath;
                if (File.Exists(path))
                {
                    try
                    {
                        var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                        var deserialized = JsonSerializer.Deserialize<ThemeSettings>(json);
                        if (deserialized != null)
                        {
                            deserialized.ThemeValue = Math.Clamp(deserialized.ThemeValue, 0.0, 1.0);
                            deserialized.PlayerHudAppearance = PlayerHudAppearanceHelper.Sanitize(deserialized.PlayerHudAppearance);
                            deserialized.PlayerHudStyle = PlayerHudStyleHelper.Sanitize(deserialized.PlayerHudStyle);
                            deserialized.PlayerHudSizePercent = PlayerHudSizeHelper.Sanitize(deserialized.PlayerHudSizePercent);
                            _currentSettings = deserialized;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to deserialize ThemeSettings from {Path} during HUD style update.", path);
                        _currentSettings = new ThemeSettings();
                    }
                }

                _isLoaded = true;
            }

            if (_currentSettings.PlayerHudStyle != sanitized || !File.Exists(SettingsFilePath))
            {
                _currentSettings.PlayerHudStyle = sanitized;
                await SaveInternalAsync(_currentSettings).ConfigureAwait(false);
                toNotify = _currentSettings;
            }
        }
        finally
        {
            _lock.Release();
        }

        if (toNotify != null)
        {
            SettingsChanged?.Invoke(toNotify);
        }
    }

    public async Task UpdatePlayerHudSizeAsync(int sizePercent)
    {
        var sanitized = PlayerHudSizeHelper.Sanitize(sizePercent);
        ThemeSettings? toNotify = null;

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_isLoaded)
            {
                var path = SettingsFilePath;
                if (File.Exists(path))
                {
                    try
                    {
                        var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                        var deserialized = JsonSerializer.Deserialize<ThemeSettings>(json);
                        if (deserialized != null)
                        {
                            deserialized.ThemeValue = Math.Clamp(deserialized.ThemeValue, 0.0, 1.0);
                            deserialized.PlayerHudAppearance = PlayerHudAppearanceHelper.Sanitize(deserialized.PlayerHudAppearance);
                            deserialized.PlayerHudStyle = PlayerHudStyleHelper.Sanitize(deserialized.PlayerHudStyle);
                            deserialized.PlayerHudSizePercent = PlayerHudSizeHelper.Sanitize(deserialized.PlayerHudSizePercent);
                            _currentSettings = deserialized;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to deserialize ThemeSettings from {Path} during HUD size update.", path);
                        _currentSettings = new ThemeSettings();
                    }
                }

                _isLoaded = true;
            }

            if (_currentSettings.PlayerHudSizePercent != sanitized || !File.Exists(SettingsFilePath))
            {
                _currentSettings.PlayerHudSizePercent = sanitized;
                await SaveInternalAsync(_currentSettings).ConfigureAwait(false);
                toNotify = _currentSettings;
            }
        }
        finally
        {
            _lock.Release();
        }

        if (toNotify != null)
        {
            SettingsChanged?.Invoke(toNotify);
        }
    }

    public async Task UpdateMiniPlayerAlwaysOnTopAsync(bool alwaysOnTop)
    {
        ThemeSettings? toNotify = null;

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_isLoaded)
            {
                var path = SettingsFilePath;
                if (File.Exists(path))
                {
                    try
                    {
                        var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                        var deserialized = JsonSerializer.Deserialize<ThemeSettings>(json);
                        if (deserialized != null)
                        {
                            deserialized.ThemeValue = Math.Clamp(deserialized.ThemeValue, 0.0, 1.0);
                            deserialized.PlayerHudAppearance = PlayerHudAppearanceHelper.Sanitize(deserialized.PlayerHudAppearance);
                            deserialized.PlayerHudStyle = PlayerHudStyleHelper.Sanitize(deserialized.PlayerHudStyle);
                            deserialized.PlayerHudSizePercent = PlayerHudSizeHelper.Sanitize(deserialized.PlayerHudSizePercent);
                            _currentSettings = deserialized;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to deserialize ThemeSettings from {Path} during mini player update.", path);
                        _currentSettings = new ThemeSettings();
                    }
                }

                _isLoaded = true;
            }

            if (_currentSettings.MiniPlayerAlwaysOnTop != alwaysOnTop || !File.Exists(SettingsFilePath))
            {
                _currentSettings.MiniPlayerAlwaysOnTop = alwaysOnTop;
                await SaveInternalAsync(_currentSettings).ConfigureAwait(false);
                toNotify = _currentSettings;
            }
        }
        finally
        {
            _lock.Release();
        }

        if (toNotify != null)
        {
            SettingsChanged?.Invoke(toNotify);
        }
    }

    private async Task SaveInternalAsync(ThemeSettings settings)
    {
        try
        {
            _storagePathService.EnsureDirectoriesCreated();
            var path = SettingsFilePath;
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });

            var tempPath = path + ".tmp";
            await File.WriteAllTextAsync(tempPath, json).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist ThemeSettings to disk.");
        }
    }
}
