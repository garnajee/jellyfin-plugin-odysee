// PROTOTYPE phase 0
using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

/// <summary>
/// Lit un entier 64 bits donné en nombre ou en chaîne ; renvoie null si la valeur est absente ou invalide
/// (une métadonnée mal formée ne doit pas faire échouer toute une liste).
/// </summary>
public sealed class LenientInt64Converter : JsonConverter<long?>
{
    /// <inheritdoc />
    public override bool HandleNull => true;

    /// <inheritdoc />
    public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l))
                {
                    return l;
                }

                return reader.TryGetDouble(out var d) && d is >= long.MinValue and <= long.MaxValue ? (long)d : null;
            case JsonTokenType.String:
                var s = reader.GetString();
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }

                return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var pd) && pd is >= long.MinValue and <= long.MaxValue ? (long)pd : null;
            default:
                reader.Skip();
                return null;
        }
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (value.HasValue)
        {
            writer.WriteNumberValue(value.Value);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}

/// <summary>
/// Variante 32 bits de <see cref="LenientInt64Converter"/>.
/// </summary>
public sealed class LenientInt32Converter : JsonConverter<int?>
{
    private static readonly LenientInt64Converter _inner = new();

    /// <inheritdoc />
    public override bool HandleNull => true;

    /// <inheritdoc />
    public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = _inner.Read(ref reader, typeof(long?), options);
        return value is >= int.MinValue and <= int.MaxValue ? (int)value.Value : null;
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (value.HasValue)
        {
            writer.WriteNumberValue(value.Value);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}
