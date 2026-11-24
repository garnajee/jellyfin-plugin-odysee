using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>Élément Odysee authentique visé par une requête.</summary>
/// <param name="Item">Élément de la bibliothèque.</param>
/// <param name="ClaimId">Claim (de <c>ProviderIds</c>, Id externe vérifié par HMAC).</param>
/// <param name="Unavailable">Élément affiché comme indisponible (payant, membres, location ; A5).</param>
public sealed record OdyseeTarget(BaseItem Item, string ClaimId, bool Unavailable);

/// <summary>Issue notée pendant une requête (rappel dynamique) pour la réponse <c>PlaybackInfo</c>.</summary>
public enum PlaybackOutcome
{
    /// <summary>Rien à signaler.</summary>
    None,

    /// <summary>Claim refusé par la garde : <c>NotAllowed</c>.</summary>
    GuardRefused,

    /// <summary>429 d'Odysee ou budget gelé : <c>RateLimitExceeded</c>.</summary>
    RateLimited,
}

/// <summary>
/// Point commun des filtres et du rappel dynamique : identification d'un élément Odysee authentique (RS-F6, RS-M3),
/// identité de l'appelant lue uniquement dans le principal (RS-M5), empreinte d'utilisateur pour le budget et les
/// statistiques, mémoire des refus de la garde (la liste vide du rappel reste 5 min dans le cache de l'hôte).
/// </summary>
public sealed class PlaybackGate : IDisposable
{
    /// <summary>Clé de <c>HttpContext.Items</c> portant l'issue notée par le rappel.</summary>
    public const string OutcomeItemKey = "Odysee.Playback.Outcome";

    /// <summary>Durée de mémoire d'un refus de la garde (supérieure aux 5 min du cache de l'hôte).</summary>
    public static readonly TimeSpan RefusalMemory = TimeSpan.FromMinutes(10);

    private readonly OdyseeItemLookup _lookup;
    private readonly IItemIdentityVerifier _verifier;
    private readonly TimeProvider _time;
    private readonly HMACSHA256 _fingerprintKey = new(RandomNumberGenerator.GetBytes(32));
    private readonly object _hmacLock = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _guardRefused = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackGate"/> class.
    /// </summary>
    /// <param name="lookup">Recherche d'éléments Odysee.</param>
    /// <param name="verifier">Vérification des Id externes.</param>
    /// <param name="time">Horloge (null = système).</param>
    public PlaybackGate(OdyseeItemLookup lookup, IItemIdentityVerifier verifier, TimeProvider? time = null)
    {
        _lookup = lookup;
        _verifier = verifier;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Élément Odysee par son Id interne (argument d'action lié).
    /// </summary>
    /// <param name="itemId">Id.</param>
    /// <returns>La cible, ou null si l'élément n'est pas un élément Odysee authentique.</returns>
    public OdyseeTarget? FromItemId(Guid itemId) => ToTarget(_lookup.GetOdyseeItem(itemId));

    /// <summary>
    /// Élément Odysee par son Id externe (rappel dynamique).
    /// </summary>
    /// <param name="externalId">Id externe.</param>
    /// <returns>La cible, ou null.</returns>
    public OdyseeTarget? FromExternalId(string externalId) => ToTarget(_lookup.FindByExternalId(externalId));

    /// <summary>
    /// Indique si l'élément est un élément du canal Odysee (même non authentique), pour refuser sans fuite.
    /// </summary>
    /// <param name="itemId">Id.</param>
    /// <returns>Vrai si l'élément appartient au canal.</returns>
    public bool IsChannelItem(Guid itemId) => _lookup.GetOdyseeItem(itemId) is not null;

    /// <summary>
    /// Indique si l'élément Odysee appartient au canal privé d'un autre utilisateur que <paramref name="userId"/>.
    /// </summary>
    /// <param name="item">Élément Odysee.</param>
    /// <param name="userId">Utilisateur du principal (null : anonyme ou clé API).</param>
    /// <returns>Vrai si l'utilisateur n'en est pas le propriétaire.</returns>
    public bool IsForeign(BaseItem item, Guid? userId)
        => _lookup.IsForeign(item, userId);

    /// <summary>
    /// Utilisateur du principal : Guid non vide du claim <c>Jellyfin-UserId</c>, sinon null (anonyme ou clé API,
    /// dont le Guid vaut <c>000…0</c>, VÉRIFIÉ L0.3).
    /// </summary>
    /// <param name="principal">Principal de la requête.</param>
    /// <returns>L'Id, ou null.</returns>
    public static Guid? PrincipalUserId(ClaimsPrincipal? principal)
    {
        var raw = principal?.FindFirst(OdyseeConstants.UserIdClaimType)?.Value;
        return Guid.TryParse(raw, out var id) && !id.Equals(Guid.Empty) ? id : null;
    }

    /// <summary>
    /// Empreinte opaque d'un utilisateur (HMAC sous une clé de démarrage, domaine <c>odysee:stats:user:</c>,
    /// 8 caractères) : clé du budget et des statistiques, jamais l'Id ni le nom.
    /// </summary>
    /// <param name="userId">Utilisateur.</param>
    /// <returns>L'empreinte.</returns>
    public string UserKey(Guid userId)
    {
        byte[] mac;
        var input = Encoding.UTF8.GetBytes("odysee:stats:user:" + userId.ToString("N"));
        lock (_hmacLock)
        {
            mac = _fingerprintKey.ComputeHash(input);
        }

        return Convert.ToHexString(mac, 0, 4).ToLowerInvariant();
    }

    /// <summary>Note un refus de la garde pour ce claim.</summary>
    /// <param name="claimId">Claim.</param>
    public void NoteGuardRefusal(string claimId)
    {
        var now = _time.GetUtcNow();
        if (_guardRefused.Count > 1024)
        {
            foreach (var stale in _guardRefused.Where(p => p.Value <= now).Select(p => p.Key).ToList())
            {
                _guardRefused.TryRemove(stale, out _);
            }
        }

        _guardRefused[claimId] = now + RefusalMemory;
    }

    /// <summary>Indique si la garde a refusé ce claim récemment.</summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>Vrai si refusé.</returns>
    public bool WasRefusedByGuard(string claimId)
        => _guardRefused.TryGetValue(claimId, out var until) && until > _time.GetUtcNow();

    /// <summary>
    /// Note une issue pour la requête en cours (lue par le filtre de <c>PlaybackInfo</c>).
    /// </summary>
    /// <param name="context">Contexte HTTP (null hors requête).</param>
    /// <param name="outcome">Issue.</param>
    public static void NoteOutcome(HttpContext? context, PlaybackOutcome outcome)
    {
        if (context is not null && outcome != PlaybackOutcome.None)
        {
            context.Items[OutcomeItemKey] = outcome;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _fingerprintKey.Dispose();

    private OdyseeTarget? ToTarget(BaseItem? item)
    {
        if (item is null || item.IsFolder
            || !item.ProviderIds.TryGetValue(ItemIdentity.ProviderKey, out var claimId)
            || !ClaimAccessGuard.IsClaimId(claimId)
            || _lookup.ScopeOf(item) is not { } scope
            || !_verifier.IsAuthentic(item.ExternalId, claimId, scope))
        {
            return null;
        }

        var unavailable = item.Tags.Contains(ContentPolicy.UnavailableTag, StringComparer.Ordinal);
        return new OdyseeTarget(item, claimId, unavailable);
    }
}
