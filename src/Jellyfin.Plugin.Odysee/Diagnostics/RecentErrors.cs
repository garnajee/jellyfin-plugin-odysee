using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Odysee.Security;

namespace Jellyfin.Plugin.Odysee.Diagnostics;

/// <summary>
/// A recent API error (ADR-006 §3): UTC timestamp, capability, kind, symbolic operation, sanitized message.
/// Never parameters, search term, signed URL, token, Id or user name.
/// </summary>
/// <param name="TimestampUtc">UTC timestamp.</param>
/// <param name="Capability">Capability.</param>
/// <param name="Kind">Kind (<c>Timeout</c>, <c>Http 503</c>, <c>JsonRpc -32603</c>...).</param>
/// <param name="Operation">Symbolic operation (<c>claim_search</c>, <c>lighthouse.search</c>, <c>rss.head</c>...).</param>
/// <param name="Message">Message sanitized by <see cref="LogRedactor"/> and truncated.</param>
public sealed record RecentError(DateTimeOffset TimestampUtc, OdyseeCapability Capability, string Kind, string Operation, string Message);

/// <summary>
/// Ring of the last API errors, in memory (ADR-006 §3).
/// </summary>
/// <remarks>
/// Depends on <c>Security.LogRedactor</c>: a named deviation from the ADR-001 layer table ("Diagnostics depends on
/// nothing"), required by ADR-006 §3 ("message sanitized by LogRedactor"); the sanitizing is done here, on entry,
/// so as not to depend on the discipline of the callers.
/// </remarks>
public sealed partial class RecentErrors
{
    /// <summary>Capacity of the ring.</summary>
    public const int Capacity = 50;

    /// <summary>Maximum length of a kept message.</summary>
    public const int MaxMessageLength = 300;

    private readonly RecentError[] _ring = new RecentError[Capacity];
    private readonly object _lock = new();
    private readonly TimeProvider _timeProvider;
    private int _next;
    private int _count;

    /// <summary>
    /// Initializes a new instance of the <see cref="RecentErrors"/> class.
    /// </summary>
    /// <param name="timeProvider">Clock (null = system).</param>
    public RecentErrors(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Records an error. Labels outside the set <c>[A-Za-z0-9 ._:+-]{1,64}</c> are replaced by
    /// "unknown" (they must carry no data); the message is sanitized then truncated.
    /// </summary>
    /// <param name="capability">Capability.</param>
    /// <param name="kind">Kind.</param>
    /// <param name="operation">Symbolic operation.</param>
    /// <param name="message">Message (sanitized here).</param>
    public void Record(OdyseeCapability capability, string? kind, string? operation, string? message)
    {
        var cleaned = LogRedactor.RedactText(message);
        if (cleaned.Length > MaxMessageLength)
        {
            cleaned = cleaned[..MaxMessageLength] + "…";
        }

        var entry = new RecentError(_timeProvider.GetUtcNow(), capability, Label(kind), Label(operation), cleaned);
        lock (_lock)
        {
            _ring[_next] = entry;
            _next = (_next + 1) % Capacity;
            _count = Math.Min(_count + 1, Capacity);
        }
    }

    /// <summary>
    /// Returns the errors, from the most recent to the oldest.
    /// </summary>
    /// <returns>The errors.</returns>
    public IReadOnlyList<RecentError> Snapshot()
    {
        lock (_lock)
        {
            var result = new List<RecentError>(_count);
            for (var i = 1; i <= _count; i++)
            {
                result.Add(_ring[(_next - i + Capacity) % Capacity]);
            }

            return result;
        }
    }

    /// <summary>Empties the ring.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_ring);
            _next = 0;
            _count = 0;
        }
    }

    private static string Label(string? value)
        => value is not null && LabelRegex().IsMatch(value) ? value : "unknown";

    [GeneratedRegex(@"^[A-Za-z0-9 ._:+\-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LabelRegex();
}
