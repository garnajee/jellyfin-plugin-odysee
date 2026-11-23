using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Odysee.Security;

namespace Jellyfin.Plugin.Odysee.Diagnostics;

/// <summary>
/// Une erreur API récente (ADR-006 §3) : horodatage UTC, capacité, type, opération symbolique, message nettoyé.
/// Jamais de paramètres, de terme de recherche, d'URL signée, de jeton, d'Id ni de nom d'utilisateur.
/// </summary>
/// <param name="TimestampUtc">Horodatage UTC.</param>
/// <param name="Capability">Capacité.</param>
/// <param name="Kind">Type (<c>Timeout</c>, <c>Http 503</c>, <c>JsonRpc -32603</c>…).</param>
/// <param name="Operation">Opération symbolique (<c>claim_search</c>, <c>lighthouse.search</c>, <c>rss.head</c>…).</param>
/// <param name="Message">Message nettoyé par <see cref="LogRedactor"/> et tronqué.</param>
public sealed record RecentError(DateTimeOffset TimestampUtc, OdyseeCapability Capability, string Kind, string Operation, string Message);

/// <summary>
/// Anneau des dernières erreurs API, en mémoire (ADR-006 §3).
/// </summary>
/// <remarks>
/// Dépend de <c>Security.LogRedactor</c> : écart nommé à la table des couches d'ADR-001 (« Diagnostics ne dépend de
/// rien »), imposé par ADR-006 §3 (« message nettoyé par LogRedactor ») ; le nettoyage est fait ici, à l'entrée,
/// pour ne pas dépendre de la discipline des appelants.
/// </remarks>
public sealed partial class RecentErrors
{
    /// <summary>Capacité de l'anneau.</summary>
    public const int Capacity = 50;

    /// <summary>Longueur maximale d'un message conservé.</summary>
    public const int MaxMessageLength = 300;

    private readonly RecentError[] _ring = new RecentError[Capacity];
    private readonly object _lock = new();
    private readonly TimeProvider _timeProvider;
    private int _next;
    private int _count;

    /// <summary>
    /// Initializes a new instance of the <see cref="RecentErrors"/> class.
    /// </summary>
    /// <param name="timeProvider">Horloge (null = système).</param>
    public RecentErrors(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Enregistre une erreur. Les libellés hors du jeu <c>[A-Za-z0-9 ._:+-]{1,64}</c> sont remplacés par
    /// « unknown » (ils ne doivent porter aucune donnée) ; le message est nettoyé puis tronqué.
    /// </summary>
    /// <param name="capability">Capacité.</param>
    /// <param name="kind">Type.</param>
    /// <param name="operation">Opération symbolique.</param>
    /// <param name="message">Message (nettoyé ici).</param>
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
    /// Renvoie les erreurs, de la plus récente à la plus ancienne.
    /// </summary>
    /// <returns>Les erreurs.</returns>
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

    /// <summary>Vide l'anneau.</summary>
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
