using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MovieTime.Core.Theme;

/// <summary>
/// Visual appearance mode for the video player HUD controls.
/// </summary>
public enum PlayerHudAppearance
{
    /// <summary>
    /// A restrained dark-tinted surface shared by the Classic and Minimal HUD layouts.
    /// </summary>
    Tinted = 0,

    /// <summary>
    /// River's original translucent Glass surface. The Transparent value is retained for saved-setting compatibility.
    /// </summary>
    Transparent = 1,

    /// <summary>
    /// Native compositor backdrop blur, shared by the Classic and Minimal HUD layouts.
    /// </summary>
    Blur = 2
}

/// <summary>
/// Layout style for the video player HUD. Independent from <see cref="PlayerHudAppearance"/>.
/// </summary>
public enum PlayerHudStyle
{
    /// <summary>
    /// River's existing HUD layout, unchanged.
    /// </summary>
    Classic = 0,

    /// <summary>
    /// Compact floating capsule with the timeline and time above streamlined playback controls.
    /// </summary>
    Minimal = 1
}

/// <summary>
/// Helper utilities for normalizing <see cref="PlayerHudStyle"/> values safely.
/// </summary>
public static class PlayerHudStyleHelper
{
    /// <summary>
    /// Default HUD style for new installations and for settings that never recorded an explicit choice.
    /// </summary>
    public const PlayerHudStyle Default = PlayerHudStyle.Minimal;

    public static PlayerHudStyle Sanitize(PlayerHudStyle value)
    {
        return Enum.IsDefined(typeof(PlayerHudStyle), value) ? value : Default;
    }

    public static PlayerHudStyle ParseOrDefault(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return Default;
        }

        if (Enum.TryParse<PlayerHudStyle>(rawValue.Trim(), ignoreCase: true, out var parsed) &&
            Enum.IsDefined(typeof(PlayerHudStyle), parsed))
        {
            return parsed;
        }

        return Default;
    }
}

/// <summary>
/// Resilient JSON converter for <see cref="PlayerHudStyle"/>. Missing or unknown values fall back to the default style.
/// </summary>
public sealed class ResilientPlayerHudStyleConverter : JsonConverter<PlayerHudStyle>
{
    public override PlayerHudStyle Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return PlayerHudStyleHelper.ParseOrDefault(reader.GetString());
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int numericValue))
        {
            return PlayerHudStyleHelper.Sanitize((PlayerHudStyle)numericValue);
        }

        if (reader.TokenType == JsonTokenType.StartObject || reader.TokenType == JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return PlayerHudStyleHelper.Default;
    }

    public override void Write(Utf8JsonWriter writer, PlayerHudStyle value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(PlayerHudStyleHelper.Sanitize(value).ToString());
    }
}

/// <summary>
/// Helper utilities for normalizing <see cref="PlayerHudAppearance"/> values safely.
/// </summary>
public static class PlayerHudAppearanceHelper
{
    public const PlayerHudAppearance Default = PlayerHudAppearance.Tinted;

    public static PlayerHudAppearance Sanitize(PlayerHudAppearance value)
    {
        return Enum.IsDefined(typeof(PlayerHudAppearance), value) ? value : Default;
    }

    public static PlayerHudAppearance ParseOrDefault(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return Default;
        }

        var normalized = rawValue.Trim();
        if (string.Equals(normalized, "Glass", StringComparison.OrdinalIgnoreCase))
        {
            return PlayerHudAppearance.Transparent;
        }

        if (Enum.TryParse<PlayerHudAppearance>(normalized, ignoreCase: true, out var parsed) &&
            Enum.IsDefined(typeof(PlayerHudAppearance), parsed))
        {
            return parsed;
        }

        return Default;
    }
}

/// <summary>
/// Resilient JSON converter for <see cref="PlayerHudAppearance"/> that gracefully falls back
/// to <see cref="PlayerHudAppearance.Tinted"/> when encountering unknown or malformed values.
/// </summary>
public sealed class ResilientPlayerHudAppearanceConverter : JsonConverter<PlayerHudAppearance>
{
    public override PlayerHudAppearance Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return PlayerHudAppearanceHelper.ParseOrDefault(reader.GetString());
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int numericValue))
        {
            var cast = (PlayerHudAppearance)numericValue;
            return PlayerHudAppearanceHelper.Sanitize(cast);
        }

        if (reader.TokenType == JsonTokenType.StartObject || reader.TokenType == JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return PlayerHudAppearanceHelper.Default;
    }

    public override void Write(Utf8JsonWriter writer, PlayerHudAppearance value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(PlayerHudAppearanceHelper.Sanitize(value).ToString());
    }
}
