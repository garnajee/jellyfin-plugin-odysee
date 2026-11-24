using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Controller.Channels;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Transforme les claims retenus d'un dossier en éléments de canal : lisibles (source dynamique fournie à la lecture,
/// ADR-003 §2) ou affichés comme indisponibles (aucune source, jamais d'appel de flux ; arbitrage A5).
/// </summary>
public sealed class CatalogItemMapper
{
    private readonly IItemIdentityProvider _identity;
    private readonly IOdyseeSettings _settings;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatalogItemMapper"/> class.
    /// </summary>
    /// <param name="identity">Identité des éléments (Id externes à clé secrète).</param>
    /// <param name="settings">Réglages.</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    public CatalogItemMapper(IItemIdentityProvider identity, IOdyseeSettings settings, TimeProvider? timeProvider = null)
    {
        _identity = identity;
        _settings = settings;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Gets a value indicating whether <c>Studios</c> reçoit le titre de la chaîne. Faux tant que L0.12 (entités Studio
    /// créées par l'hôte, route <c>/Studios/{nom}/Images</c> anonyme) n'est pas vérifié en conteneur (plan, L0.12).
    /// </summary>
    internal static bool PopulateStudios => false;

    /// <summary>
    /// Convertit les entrées d'un dossier ; la garde est réévaluée pour chaque claim (défense en profondeur).
    /// </summary>
    /// <param name="entries">Entrées retenues par <see cref="FolderCatalog"/>.</param>
    /// <returns>Les éléments de canal.</returns>
    public List<ChannelItemInfo> Map(IReadOnlyList<CatalogEntry> entries)
        => Map(entries, _identity.GetItemExternalId);

    /// <summary>
    /// Convertit les entrées d'un dossier d'un canal privé : Id externes de la portée de l'emplacement.
    /// </summary>
    /// <param name="entries">Entrées retenues.</param>
    /// <param name="scope">Portée de l'emplacement (<see cref="ItemIdentity.SlotScope"/>).</param>
    /// <returns>Les éléments de canal.</returns>
    public List<ChannelItemInfo> Map(IReadOnlyList<CatalogEntry> entries, string scope)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        return Map(entries, claimId => _identity.GetSlotItemExternalId(scope, claimId));
    }

    private List<ChannelItemInfo> Map(IReadOnlyList<CatalogEntry> entries, Func<string, string> externalId)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var rating = _settings.OfficialRating;
        var now = _timeProvider.GetUtcNow();
        var items = new List<ChannelItemInfo>(entries.Count);

        foreach (var entry in entries)
        {
            // La raison portée par l'entrée n'est pas crue sur parole.
            var decision = ClaimAccessGuard.Evaluate(entry.Claim, now);
            var claimId = entry.Claim.ClaimId!;
            switch (decision.Availability)
            {
                case ClaimAvailability.Playable:
                    items.Add(ClaimMapper.ToChannelItem(
                        entry.Claim,
                        externalId(claimId),
                        rating,
                        includeStudios: PopulateStudios));
                    break;
                case ClaimAvailability.Unavailable when _settings.ShowRestrictedAsUnavailable:
                    items.Add(ClaimMapper.ToChannelItem(
                        entry.Claim,
                        externalId(claimId),
                        rating,
                        decision.Reason,
                        PopulateStudios));
                    break;
                default:
                    break;
            }
        }

        return items;
    }
}
