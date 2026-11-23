using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Playback;
using MediaBrowser.Controller.Channels;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Transforme les claims retenus d'un dossier en éléments de canal : lisibles (source = relais local) ou affichés
/// comme indisponibles (aucune source, aucun relais, jamais d'appel de flux ; arbitrage A5).
/// </summary>
public sealed class CatalogItemMapper
{
    private readonly IItemIdentityProvider _identity;
    private readonly PlayPathBuilder _pathBuilder;
    private readonly IOdyseeSettings _settings;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatalogItemMapper"/> class.
    /// </summary>
    /// <param name="identity">Identité des éléments (Id externes à clé secrète).</param>
    /// <param name="pathBuilder">Constructeur d'URL de relais.</param>
    /// <param name="settings">Réglages.</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    public CatalogItemMapper(IItemIdentityProvider identity, PlayPathBuilder pathBuilder, IOdyseeSettings settings, TimeProvider? timeProvider = null)
    {
        _identity = identity;
        _pathBuilder = pathBuilder;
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
    /// <param name="localBaseUrl">Adresse locale du serveur (relais), ex. <c>http://127.0.0.1:8096</c>.</param>
    /// <returns>Les éléments de canal.</returns>
    public List<ChannelItemInfo> Map(IReadOnlyList<CatalogEntry> entries, string localBaseUrl)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var codecs = new DeclaredCodecs(_settings.AssumedVideoCodec, _settings.AssumedAudioCodec);
        var revision = _settings.MediaSourceRevision;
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
                        _identity.GetItemExternalId(claimId),
                        _pathBuilder.BuildRelayPath(localBaseUrl, claimId),
                        codecs,
                        revision,
                        rating,
                        includeStudios: PopulateStudios));
                    break;
                case ClaimAvailability.Unavailable when _settings.ShowRestrictedAsUnavailable:
                    items.Add(ClaimMapper.ToChannelItem(
                        entry.Claim,
                        _identity.GetItemExternalId(claimId),
                        null,
                        codecs,
                        revision,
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
