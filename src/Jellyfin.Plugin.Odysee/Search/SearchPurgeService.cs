using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>
/// Purge des résultats de recherche expirés (ADR-002 §7, §9) : toutes les 15 min, relit le dossier « Recherche » de
/// chaque canal privé dont l'ensemble des recherches vivantes a changé (expiration après 1 h sans usage, éviction) ;
/// le listage supprime par l'API officielle les vidéos qui n'y figurent plus (les vidéos regardées passent dans
/// « Conservées »). Aucun terme n'est jamais en base.
/// </summary>
public sealed class SearchPurgeService : BackgroundService
{
    /// <summary>Période de la purge.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromMinutes(15);

    private readonly SearchFolderStore _store;
    private readonly ISearchHost _host;
    private readonly UserSlotStore _slots;
    private readonly ILogger<SearchPurgeService> _logger;
    private readonly TimeProvider _time;
    private readonly IOdyseeSettings? _settings;
    private readonly Dictionary<int, string> _signatures = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchPurgeService"/> class.
    /// </summary>
    /// <param name="store">Recherches en mémoire.</param>
    /// <param name="host">Opérations de l'hôte.</param>
    /// <param name="slots">Emplacements.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="time">Horloge.</param>
    /// <param name="settings">Réglages (interrupteur général).</param>
    public SearchPurgeService(SearchFolderStore store, ISearchHost host, UserSlotStore slots, ILogger<SearchPurgeService> logger, TimeProvider time, IOdyseeSettings? settings = null)
    {
        _settings = settings;
        _store = store;
        _host = host;
        _slots = slots;
        _logger = logger;
        _time = time;
    }

    /// <summary>Une passe de purge ; ne lève jamais.</summary>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Le nombre de dossiers « Recherche » relus.</returns>
    public async Task<int> PurgeOnceAsync(CancellationToken cancellationToken)
    {
        var relisted = 0;
        if (_settings is { Enabled: false })
        {
            return relisted;
        }

        foreach (var slot in _slots.Snapshot().Where(s => s.State == SlotState.Assigned).Select(s => s.Slot))
        {
            var signature = _store.LiveSignature(slot);
            if (_signatures.TryGetValue(slot, out var previous) && string.Equals(previous, signature, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                // Premier passage après le démarrage : la table est vide, les résultats d'avant le redémarrage partent.
                await _host.ListSearchFolderAsync(slot, cancellationToken).ConfigureAwait(false);
                _signatures[slot] = signature;
                relisted++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Purge des résultats de recherche impossible ({Type})", ex.GetType().Name);
            }
        }

        if (relisted > 0)
        {
            _logger.LogDebug("Dossiers « Recherche » relus : {Count}", relisted);
        }

        return relisted;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Délai initial : la base peut ne pas être prête au démarrage.
            await Task.Delay(TimeSpan.FromMinutes(2), _time, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Period, _time);
            do
            {
                await PurgeOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Arrêt du serveur.
        }
    }
}
