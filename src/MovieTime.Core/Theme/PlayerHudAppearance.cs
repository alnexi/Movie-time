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
    /// Minimal subtle dark-tinted controls using the classic River HUD layout without heavy glass rims or docks.
    /// </summary>
    Tinted = 0,

    /// <summary>
    /// Restores River's classic translucent Liquid Glass HUD appearance with specular borders.
    /// </summary>
    Transparent = 1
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

        if (Enum.TryParse<PlayerHudAppearance>(rawValue.Trim(), ignoreCase: true, out var parsed) &&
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
