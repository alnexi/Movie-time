using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.Core.Services;

namespace MovieTime.Core.Updates;

/// <summary>
/// Persists River's automatic updater configuration and ETag cache under
/// %LocalAppData%\MovieTime\Config\update_settings.json.
/// </summary>
public interface IUpdateSettingsService
{
    UpdateSettings GetSettings();
    Task SaveSettingsAsync(UpdateSettings settings, CancellationToken cancellationToken = default);
    Task UpdateAsync(Action<UpdateSettings> mutate, CancellationToken cancellationToken = default);
}

public sealed class UpdateSettingsService : IUpdateSettingsService
{
    private const string SettingsFileName = "update_settings.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IStoragePathService _storagePathService;
    private readonly ILogger<UpdateSettingsService> _logger;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    private UpdateSettings? _cachedSettings;

    public UpdateSettingsService(
        IStoragePathService storagePathService,
        ILogger<UpdateSettingsService>? logger = null)
    {
        _storagePathService = storagePathService ?? throw new ArgumentNullException(nameof(storagePathService));
        _logger = logger ?? NullLogger<UpdateSettingsService>.Instance;
    }

    private string SettingsFilePath => Path.Combine(_storagePathService.ConfigDirectory, SettingsFileName);

    public UpdateSettings GetSettings()
    {
        _ioLock.Wait();
        try
        {
            if (_cachedSettings != null)
            {
                return _cachedSettings.Clone();
            }

            var path = SettingsFilePath;
            if (File.Exists(path))
            {
                try
                {
                    var json = File.ReadAllText(path);
                    var deserialized = JsonSerializer.Deserialize<UpdateSettings>(json);
                    if (deserialized != null)
                    {
                        _cachedSettings = Sanitize(deserialized);
                        return _cachedSettings.Clone();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Invalid or corrupted update settings at {Path}. Falling back to safe defaults.", path);
                }
            }

            _cachedSettings = new UpdateSettings();
            return _cachedSettings.Clone();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveSettingsAsync(UpdateSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var sanitized = Sanitize(settings.Clone());
            _cachedSettings = sanitized;
            await WriteToDiskAsync(sanitized, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task UpdateAsync(Action<UpdateSettings> mutate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutate);

        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = (_cachedSettings ?? LoadFromDiskUnlocked()).Clone();
            mutate(current);
            var sanitized = Sanitize(current);
            _cachedSettings = sanitized;
            await WriteToDiskAsync(sanitized, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private UpdateSettings LoadFromDiskUnlocked()
    {
        var path = SettingsFilePath;
        if (File.Exists(path))
        {
            try
            {
                var json = File.ReadAllText(path);
                var deserialized = JsonSerializer.Deserialize<UpdateSettings>(json);
                if (deserialized != null)
                {
                    return Sanitize(deserialized);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Invalid update settings at {Path}; using defaults.", path);
            }
        }

        return new UpdateSettings();
    }

    private static UpdateSettings Sanitize(UpdateSettings settings)
    {
        // Validate SkippedVersion if present; discard invalid strings cleanly
        if (!string.IsNullOrWhiteSpace(settings.SkippedVersion) &&
            !SemanticVersion.TryParse(settings.SkippedVersion, out _))
        {
            settings.SkippedVersion = null;
        }

        if (!string.IsNullOrWhiteSpace(settings.DownloadedInstallerSha256) &&
            !UpdateSecurityPolicy.IsValidSha256Hex(settings.DownloadedInstallerSha256))
        {
            settings.DownloadedInstallerSha256 = null;
        }

        // Invalid or out-of-range test channel values fall back safely to Stable without touching unrelated settings.
        if (!UpdateChannelClassifier.IsValidTestChannel(settings.PreferredTestChannel))
        {
            settings.ReceiveTestUpdates = false;
            settings.PreferredTestChannel = UpdateChannel.PreRelease;
        }

        return settings;
    }

    private async Task WriteToDiskAsync(UpdateSettings settings, CancellationToken cancellationToken)
    {
        var path = SettingsFilePath;
        var tempPath = path + ".tmp";

        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(settings, JsonOptions);
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempPath);
            _logger.LogError(ex, "Failed to persist update settings to {Path}", path);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort cleanup
        }
    }
}
