using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>
/// Single-use tickets for the loopback endpoint (ADR-003 §3a step 7, RS-M1): server-side credit, per claim, deposited by
/// <see cref="StreamGuardFilter"/> just before the authorised stream action and consumed by the loopback GET that this action
/// issues synchronously. Expiry 10 s; at most 4 pending tickets per claim and 64 in total (the oldest is
/// removed). Denial is the rule: a host action absent from the deny list gets no ticket.
/// </summary>
public sealed class RelayTicketStore
{
    /// <summary>Lifetime of a ticket.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(10);

    /// <summary>Pending tickets per claim.</summary>
    public const int MaxPerClaim = 4;

    /// <summary>Pending tickets in total.</summary>
    public const int MaxTotal = 64;

    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly LinkedList<Ticket> _tickets = new();
    private long _expired;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayTicketStore"/> class.
    /// </summary>
    /// <param name="time">Clock (null = system).</param>
    public RelayTicketStore(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Gets the number of tickets that expired without being consumed (statistic).</summary>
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

    /// <summary>Gets the number of pending tickets.</summary>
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
    /// Deposits a ticket for this claim.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="userKey">User fingerprint (log only).</param>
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
    /// Atomically consumes the oldest valid ticket of this claim.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>True if a ticket was consumed.</returns>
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

        // Expirations are increasing (fixed lifetime, appended at the end): pruning from the head is enough.
    }

    private sealed record Ticket(string ClaimId, string UserKey, DateTimeOffset ExpiresAt);
}
