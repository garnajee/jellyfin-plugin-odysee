using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

/// <summary>State of a Unix timestamp read from an Odysee response.</summary>
public enum TimestampState
{
    /// <summary>Field absent.</summary>
    Absent = 0,

    /// <summary>Readable integer, zero or positive, within the bounds of <see cref="System.DateTimeOffset"/>.</summary>
    Valid,

    /// <summary>Field present but unreadable (JSON null, empty string, decimal, text, out of bounds): to be rejected.</summary>
    Unreadable,
}

/// <summary>
/// Strict reading of a Unix timestamp in seconds, given as a string (observed form, api-inventory §3) or an integer.
/// </summary>
public static class UnixTimestamp
{
    /// <summary>Largest accepted value (9999-12-31T23:59:59Z).</summary>
    public const long MaxSeconds = 253402300799;

    /// <summary>
    /// Reads the raw value.
    /// </summary>
    /// <param name="raw">Raw value.</param>
    /// <param name="seconds">Unix seconds.</param>
    /// <returns>True if the value is present and readable.</returns>
    public static bool TryRead(JsonElement raw, out long seconds)
    {
        seconds = 0;
        string? text = raw.ValueKind switch
        {
            JsonValueKind.String => raw.GetString(),
            JsonValueKind.Number => raw.GetRawText(),
            _ => null,
        };

        if (string.IsNullOrEmpty(text) || text.Length > 19)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) && seconds <= MaxSeconds;
    }

    /// <summary>
    /// Gets the state of the raw value.
    /// </summary>
    /// <param name="raw">Raw value.</param>
    /// <returns>The state.</returns>
    public static TimestampState GetState(JsonElement raw)
    {
        if (raw.ValueKind == JsonValueKind.Undefined)
        {
            return TimestampState.Absent;
        }

        return TryRead(raw, out _) ? TimestampState.Valid : TimestampState.Unreadable;
    }
}
