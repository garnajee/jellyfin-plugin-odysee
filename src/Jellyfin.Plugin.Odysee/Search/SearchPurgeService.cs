using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>
/// Purge des dossiers de recherche (ADR-002 §7) : toutes les 15 min, supprime par l'API officielle les dossiers du canal
/// dont l'Id externe <c>search:...</c> ne correspond à aucune entrée vivante de la table en mémoire. Le balayage part
/// de la base, pas de la table : après un redémarrage la table est vide, et les dossiers du prototype
/// (<c>search:&lt;terme en clair&gt;</c>) sont supprimés eux aussi, ce qui retire tout terme déjà écrit.
/// </summary>
public sealed class SearchPurgeService : BackgroundService
{
    /// <summary>Période de la purge.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromMinutes(15);

    private readonly SearchFolderStore _store;
    private readonly ISearchHost _host;
    private readonly ILogger<SearchPurgeService> _logger;
    private readonly TimeProvider _time;
    private readonly IOdyseeSettings? _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchPurgeService"/> class.
    /// </summary>
    /// <param name="store">Dossiers en mémoire.</param>
    /// <param name="host">Opérations de l'hôte.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="time">Horloge.</param>
    /// <param name="settings">Réglages (interrupteur général).</param>
    public SearchPurgeService(SearchFolderStore store, ISearchHost host, ILogger<SearchPurgeService> logger, TimeProvider time, IOdyseeSettings? settings = null)
    {
        _settings = settings;
        _store = store;
        _host = host;
        _logger = logger;
        _time = time;
    }

    /// <summary>Une passe de purge ; ne lève jamais.</summary>
    /// <returns>Le nombre de dossiers supprimés.</returns>
    public int PurgeOnce()
    {
        var removed = 0;
        if (_settings is { Enabled: false })
        {
            return removed;
        }

        try
        {
            var live = _store.LiveExternalIds();
            foreach (var folder in _host.ListSearchFolders().Where(f => !live.Contains(f.ExternalId)))
            {
                try
                {
                    _host.DeleteFolder(folder.Id);
                    removed++;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Purge d'un dossier de recherche impossible ({Type})", ex.GetType().Name);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Purge des dossiers de recherche impossible ({Type})", ex.GetType().Name);
        }

        if (removed > 0)
        {
            _logger.LogDebug("Dossiers de recherche purgés : {Count}", removed);
        }

        return removed;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Délai initial : la base peut ne pas être prête au démarrage.
            await Task.Delay(TimeSpan.FromMinutes(1), _time, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Period, _time);
            do
            {
                PurgeOnce();
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Arrêt du serveur.
        }
    }
}
