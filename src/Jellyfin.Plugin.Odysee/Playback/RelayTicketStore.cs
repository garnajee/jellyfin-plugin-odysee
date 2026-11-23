using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Tickets à usage unique du point loopback (ADR-003 §3a étape 7, RS-M1) : crédit côté serveur, par claim, déposé par
/// <see cref="StreamGuardFilter"/> juste avant l'action de flux autorisée et consommé par le GET loopback que cette action
/// émet de façon synchrone. Expiration 10 s ; au plus 4 tickets en attente par claim et 64 au total (le plus ancien est
/// retiré). Le refus est la règle : une action de l'hôte absente de la liste de refus n'obtient aucun ticket.
/// </summary>
public sealed class RelayTicketStore
{
    /// <summary>Durée de vie d'un ticket.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(10);

    /// <summary>Tickets en attente par claim.</summary>
    public const int MaxPerClaim = 4;

    /// <summary>Tickets en attente au total.</summary>
    public const int MaxTotal = 64;

    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly LinkedList<Ticket> _tickets = new();
    private long _expired;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayTicketStore"/> class.
    /// </summary>
    /// <param name="time">Horloge (null = système).</param>
    public RelayTicketStore(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Gets le nombre de tickets expirés sans être consommés (statistique).</summary>
    public long ExpiredCount
    {
        get
        {
            lock (_lock)
            {
                Prune(_time.GetUtcNow());
                return _expired;
            }
        }
    }

    /// <summary>Gets le nombre de tickets en attente.</summary>
    public int PendingCount
    {
        get
        {
            lock (_lock)
            {
                Prune(_time.GetUtcNow());
                return _tickets.Count;
            }
        }
    }

    /// <summary>
    /// Dépose un ticket pour ce claim.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="userKey">Empreinte de l'utilisateur (journal uniquement).</param>
    public void Issue(string claimId, string userKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(claimId);
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            Prune(now);
            var mine = _tickets.Where(t => string.Equals(t.ClaimId, claimId, StringComparison.Ordinal)).ToList();
            if (mine.Count >= MaxPerClaim)
            {
                _tickets.Remove(mine[0]);
            }

            if (_tickets.Count >= MaxTotal)
            {
                _tickets.RemoveFirst();
            }

            _tickets.AddLast(new Ticket(claimId, userKey, now + Lifetime));
        }
    }

    /// <summary>
    /// Consomme atomiquement le plus ancien ticket valide de ce claim.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>Vrai si un ticket a été consommé.</returns>
    public bool TryConsume(string claimId)
    {
        lock (_lock)
        {
            Prune(_time.GetUtcNow());
            for (var node = _tickets.First; node is not null; node = node.Next)
            {
                if (string.Equals(node.Value.ClaimId, claimId, StringComparison.Ordinal))
                {
                    _tickets.Remove(node);
                    return true;
                }
            }

            return false;
        }
    }

    private void Prune(DateTimeOffset now)
    {
        while (_tickets.First is { } first && first.Value.ExpiresAt <= now)
        {
            _tickets.RemoveFirst();
            _expired++;
        }

        // Les expirations sont croissantes (durée fixe, ajout en fin) : l'élagage par la tête suffit.
    }

    private sealed record Ticket(string ClaimId, string UserKey, DateTimeOffset ExpiresAt);
}
