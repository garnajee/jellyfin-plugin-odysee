using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Conservation des éléments ayant une progression (ADR-002 §3) : alimente le registre depuis les données utilisateur
/// (lecture seule : jamais d'écriture dans les UserData ni dans la base), puis, quand un élément conservé disparaît,
/// le recrée en tâche de fond sous le dossier <c>retention</c> sans parent, après 30 s d'anti-rebond. Jamais d'appel
/// réentrant depuis <c>GetChannelItems</c> (verrou global des canaux). Une passe quotidienne élague le registre et
/// rattrape les événements manqués.
/// </summary>
public sealed class RetentionService : BackgroundService
{
    /// <summary>Anti-rebond après une suppression (ADR-002 §3 point 4).</summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(30);

    /// <summary>Période de la passe d'élagage.</summary>
    public static readonly TimeSpan DailyPeriod = TimeSpan.FromDays(1);

    /// <summary>Fenêtre pendant laquelle un « vu » justifie la conservation (réglable plus tard, ADR-002 §3 point 5).</summary>
    public static readonly TimeSpan PlayedWindow = TimeSpan.FromDays(30);

    private readonly RetentionRegistry _registry;
    private readonly IRetentionHost _host;
    private readonly IItemIdentityProvider _identity;
    private readonly IItemIdentityVerifier _verifier;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly OdyseeItemLookup _lookup;
    private readonly RecentErrors _errors;
    private readonly ILogger<RetentionService> _logger;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private int _pending;
    private IOdyseeSettings? _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionService"/> class.
    /// </summary>
    /// <param name="registry">Registre.</param>
    /// <param name="host">Opérations de l'hôte.</param>
    /// <param name="identity">Identité.</param>
    /// <param name="verifier">Vérificateur d'identité.</param>
    /// <param name="libraryManager">Bibliothèque (événement de suppression).</param>
    /// <param name="userDataManager">Données utilisateur (événement d'enregistrement).</param>
    /// <param name="lookup">Id du canal.</param>
    /// <param name="errors">Erreurs récentes.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="time">Horloge.</param>
    /// <param name="settings">Réglages (interrupteur général : plus de rafraîchissement quand il est coupé).</param>
    public RetentionService(
        RetentionRegistry registry,
        IRetentionHost host,
        IItemIdentityProvider identity,
        IItemIdentityVerifier verifier,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        OdyseeItemLookup lookup,
        RecentErrors errors,
        ILogger<RetentionService> logger,
        TimeProvider time,
        IOdyseeSettings? settings = null)
        : this(registry, host, identity, verifier, libraryManager, userDataManager, lookup, errors, logger, time, (Func<TimeSpan, CancellationToken, Task>?)null)
    {
        _settings = settings;
    }

    internal RetentionService(
        RetentionRegistry registry,
        IRetentionHost host,
        IItemIdentityProvider identity,
        IItemIdentityVerifier verifier,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        OdyseeItemLookup lookup,
        RecentErrors errors,
        ILogger<RetentionService> logger,
        TimeProvider time,
        Func<TimeSpan, CancellationToken, Task>? delay)
    {
        _registry = registry;
        _host = host;
        _identity = identity;
        _verifier = verifier;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _lookup = lookup;
        _errors = errors;
        _logger = logger;
        _time = time;
        _delay = delay ?? ((span, ct) => Task.Delay(span, time, ct));
    }

    /// <summary>Gets la dernière récréation planifiée (tests).</summary>
    internal Task? LastScheduled { get; private set; }

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved += OnUserDataSaved;
        _libraryManager.ItemRemoved += OnItemRemoved;
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        _libraryManager.ItemRemoved -= OnItemRemoved;
        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _registry.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _stopping.Dispose();
        _refreshGate.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// Enregistre l'activité d'un élément (appelé par l'événement <c>UserDataSaved</c>).
    /// </summary>
    /// <param name="externalId">Id externe de l'élément.</param>
    /// <param name="claimId">Valeur de <c>ProviderIds["Odysee"]</c>.</param>
    /// <param name="resumable">Reprise en cours (position positive, non vu).</param>
    /// <param name="played">Vu.</param>
    /// <param name="favorite">Favori Jellyfin.</param>
    internal void Track(string? externalId, string? claimId, bool resumable, bool played, bool favorite)
    {
        if (!(resumable || played || favorite) || claimId is null || !_verifier.IsAuthentic(externalId, claimId))
        {
            return;
        }

        if (_registry.Touch(claimId, _time.GetUtcNow()))
        {
            _logger.LogDebug("Registre de conservation : un claim ajouté");
        }

        _ = Task.Run(() => _registry.FlushAsync(CancellationToken.None));
    }

    /// <summary>
    /// Planifie la recréation après la suppression d'un élément conservé (anti-rebond de 30 s).
    /// </summary>
    /// <param name="externalId">Id externe de l'élément supprimé.</param>
    /// <param name="claimId">Valeur de <c>ProviderIds["Odysee"]</c> (le parent est déjà effacé, §3).</param>
    internal void OnRemoved(string? externalId, string? claimId)
    {
        if (claimId is null || !_registry.Contains(claimId) || !_verifier.IsAuthentic(externalId, claimId))
        {
            return;
        }

        if (Interlocked.Exchange(ref _pending, 1) == 1)
        {
            return;
        }

        // Tâche de fond : jamais d'appel synchrone ni réentrant depuis l'événement (verrou global des canaux).
        LastScheduled = Task.Run(async () =>
        {
            try
            {
                await _delay(Debounce, _stopping.Token).ConfigureAwait(false);
                Interlocked.Exchange(ref _pending, 0);
                await RefreshAsync("removed", _stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Arrêt du serveur.
            }
        });
    }

    /// <summary>
    /// Recrée les éléments conservés manquants : nouvelle génération, dossier sans parent, listage.
    /// </summary>
    /// <param name="reason">Raison symbolique (journal).</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
    public async Task RefreshAsync(string reason, CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_identity.IsAvailable)
            {
                _logger.LogInformation("Conservation suspendue : clé d'identité indisponible.");
                return;
            }

            var generation = _registry.NextGeneration();
            await _registry.FlushAsync(cancellationToken).ConfigureAwait(false);
            var children = await _host.RefreshFolderAsync(
                _identity.GetFolderId(RetentionCatalog.FolderName),
                Domain.ItemIdentity.RetentionFolderPrefix + generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Conservation ({Reason}) : génération {Generation}, {Count} éléments", reason, generation, children);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Conservation en échec ({ErrorType})", ex.GetType().Name);
            _errors.Record(OdyseeCapability.Catalog, "retention", reason, "Conservation en échec : " + ex.GetType().Name);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// Élagage quotidien du registre (ADR-002 §3 point 5), puis récréation des éléments manquants.
    /// </summary>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
    public async Task PruneAndRefreshAsync(CancellationToken cancellationToken)
    {
        if (_settings is { Enabled: false })
        {
            return;
        }

        if (_identity.IsAvailable)
        {
            var now = _time.GetUtcNow();
            foreach (var claimId in _registry.Claims)
            {
                var activity = _host.GetActivity(_host.GetVideoId(_identity.GetItemExternalId(claimId)), now - PlayedWindow);
                var keep = activity is { } a
                    ? a.Keep
                    : _registry.LastActivity(claimId) is { } last && now - last < PlayedWindow; // absent de la base : sa reprise est détachée
                if (!keep)
                {
                    _registry.Remove(claimId);
                }
            }

            await _registry.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        await RefreshAsync("daily", cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(DailyPeriod, _time);
            await _delay(TimeSpan.FromMinutes(10), stoppingToken).ConfigureAwait(false); // laisse le serveur finir de démarrer
            do
            {
                await PruneAndRefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Arrêt du serveur.
        }
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        try
        {
            var item = e.Item;
            if (item is null || item.IsFolder || !item.ChannelId.Equals(_lookup.ChannelId))
            {
                return;
            }

            var data = e.UserData;
            Track(
                item.ExternalId,
                item.ProviderIds.GetValueOrDefault(ClaimMapper.ProviderKey),
                data is not null && data.PlaybackPositionTicks > 0 && !data.Played,
                data?.Played == true,
                data?.IsFavorite == true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Conservation : événement de données utilisateur ignoré ({ErrorType})", ex.GetType().Name);
        }
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            var item = e.Item;
            if (item is null || item.IsFolder || !item.ChannelId.Equals(_lookup.ChannelId))
            {
                return;
            }

            OnRemoved(item.ExternalId, item.ProviderIds.GetValueOrDefault(ClaimMapper.ProviderKey));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Conservation : événement de suppression ignoré ({ErrorType})", ex.GetType().Name);
        }
    }
}
