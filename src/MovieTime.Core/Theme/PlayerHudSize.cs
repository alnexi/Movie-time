using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MovieTime.Core.Theme;

/// <summary>
/// Normalizes the persistent size of the player HUD (Classic and Minimal).
/// </summary>
public static class PlayerHudSizeHelper
{
    /// <summary>
    /// Default and recommended HUD size. Used only when no size has been saved yet, so an
    /// existing preference (including a saved 50%) is always preserved.
    /// </summary>
    public const int Default = 75;
    public const int Minimum = 50;
    public const int Maximum = 150;
    public const int Step = 5;

    public static int Sanitize(int value) => Sanitize((double)value);

    public static int Sanitize(double value)
    {
        if (!double.IsFinite(value))
        {
            return Default;
        }

        var clamped = Math.Clamp(value, Minimum, Maximum);
        return (int)(Math.Round(clamped / Step, MidpointRounding.AwayFromZero) * Step);
    }
}

/// <summary>
/// Resilient converter for HUD size values. Invalid, missing, or out-of-range values
/// safely fall back to the default or the nearest supported 5% increment.
/// </summary>
public sealed class ResilientPlayerHudSizeConverter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var numericValue))
        {
            return PlayerHudSizeHelper.Sanitize(numericValue);
        }

        if (reader.TokenType == JsonTokenType.String &&
            double.TryParse(reader.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out numericValue))
        {
            return PlayerHudSizeHelper.Sanitize(numericValue);
        }

        if (reader.TokenType == JsonTokenType.StartObject || reader.TokenType == JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return PlayerHudSizeHelper.Default;
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(PlayerHudSizeHelper.Sanitize(value));
    }
}
