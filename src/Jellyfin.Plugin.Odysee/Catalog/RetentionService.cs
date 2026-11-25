using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Conservation par emplacement (ADR-002 §3, §9) : alimente le registre de l'emplacement depuis les données du seul
/// propriétaire (lecture seule : jamais d'écriture dans les UserData), puis, quand un élément conservé disparaît (sorti
/// de Tendances, recherche expirée), le recrée en tâche de fond sous le dossier « Conservées » du canal privé, après
/// 30 s d'anti-rebond. Jamais d'appel réentrant depuis <c>GetChannelItems</c> (verrou global des canaux). Une passe
/// quotidienne élague les registres et rattrape les événements manqués.
/// </summary>
public sealed class RetentionService : BackgroundService
{
    /// <summary>Anti-rebond après une suppression (ADR-002 §3 point 4).</summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(30);

    /// <summary>Période de la passe d'élagage.</summary>
    public static readonly TimeSpan DailyPeriod = TimeSpan.FromDays(1);

    /// <summary>Fenêtre pendant laquelle un « vu » justifie la conservation (ADR-002 §3 point 5).</summary>
    public static readonly TimeSpan PlayedWindow = TimeSpan.FromDays(30);

    private readonly RetentionRegistries _registries;
    private readonly IRetentionHost _host;
    private readonly IItemIdentityProvider _identity;
    private readonly IItemIdentityVerifier _verifier;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly RecentErrors _errors;
    private readonly ILogger<RetentionService> _logger;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly int[] _pending = new int[ItemIdentity.MaxSlots];
    private readonly IOdyseeSettings? _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionService"/> class.
    /// </summary>
    /// <param name="registries">Registres par emplacement.</param>
    /// <param name="host">Opérations de l'hôte.</param>
    /// <param name="identity">Identité.</param>
    /// <param name="verifier">Vérificateur d'identité.</param>
    /// <param name="libraryManager">Bibliothèque (événement de suppression).</param>
    /// <param name="userDataManager">Données utilisateur (événement d'enregistrement).</param>
    /// <param name="directory">Canaux privés.</param>
    /// <param name="errors">Erreurs récentes.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="time">Horloge.</param>
    /// <param name="settings">Réglages (interrupteur général).</param>
    public RetentionService(
        RetentionRegistries registries,
        IRetentionHost host,
        IItemIdentityProvider identity,
        IItemIdentityVerifier verifier,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        PrivateChannelDirectory directory,
        RecentErrors errors,
        ILogger<RetentionService> logger,
        TimeProvider time,
        IOdyseeSettings? settings = null)
        : this(registries, host, identity, verifier, libraryManager, userDataManager, directory, errors, logger, time, null, settings)
    {
    }

    internal RetentionService(
        RetentionRegistries registries,
        IRetentionHost host,
        IItemIdentityProvider identity,
        IItemIdentityVerifier verifier,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        PrivateChannelDirectory directory,
        RecentErrors errors,
        ILogger<RetentionService> logger,
        TimeProvider time,
        Func<TimeSpan, CancellationToken, Task>? delay,
        IOdyseeSettings? settings = null)
    {
        _registries = registries;
        _host = host;
        _identity = identity;
        _verifier = verifier;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _directory = directory;
        _errors = errors;
        _logger = logger;
        _time = time;
        _settings = settings;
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
            await _registries.FlushAllAsync(CancellationToken.None).ConfigureAwait(false);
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
    /// Enregistre l'activité du propriétaire sur un élément de son canal (événement <c>UserDataSaved</c>).
    /// </summary>
    /// <param name="slot">Emplacement du canal de l'élément.</param>
    /// <param name="userId">Utilisateur dont les données ont changé.</param>
    /// <param name="externalId">Id externe de l'élément.</param>
    /// <param name="claimId">Valeur de <c>ProviderIds["Odysee"]</c>.</param>
    /// <param name="resumable">Reprise en cours.</param>
    /// <param name="played">Vu.</param>
    /// <param name="favorite">Favori Jellyfin.</param>
    internal void Track(int slot, Guid userId, string? externalId, string? claimId, bool resumable, bool played, bool favorite)
    {
        if (!(resumable || played || favorite) || claimId is null
            || !_directory.Slots.IsOwner(slot, userId)
            || _directory.Slots.Scope(slot) is not { } scope
            || !_verifier.IsAuthentic(externalId, claimId, scope))
        {
            return;
        }

        var registry = _registries.For(slot);
        if (registry.Touch(claimId, _time.GetUtcNow()))
        {
            _logger.LogDebug("Registre de conservation de l'emplacement {Slot} : un claim ajouté", slot);
        }

        _ = Task.Run(() => registry.FlushAsync(CancellationToken.None));
    }

    /// <summary>
    /// Planifie la recréation après la suppression d'un élément conservé (anti-rebond de 30 s par emplacement).
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="externalId">Id externe de l'élément supprimé.</param>
    /// <param name="claimId">Valeur de <c>ProviderIds["Odysee"]</c>.</param>
    internal void OnRemoved(int slot, string? externalId, string? claimId)
    {
        if (claimId is null
            || !_registries.For(slot).Contains(claimId)
            || _directory.Slots.Scope(slot) is not { } scope
            || !_verifier.IsAuthentic(externalId, claimId, scope))
        {
            return;
        }

        if (Interlocked.Exchange(ref _pending[slot], 1) == 1)
        {
            return;
        }

        // Tâche de fond : jamais d'appel synchrone ni réentrant depuis l'événement (verrou global des canaux).
        LastScheduled = Task.Run(async () =>
        {
            try
            {
                await _delay(Debounce, _stopping.Token).ConfigureAwait(false);
                Interlocked.Exchange(ref _pending[slot], 0);
                await RefreshAsync(slot, "removed", _stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Arrêt du serveur.
            }
        });
    }

    /// <summary>
    /// Recrée les éléments conservés manquants d'un emplacement : listage du dossier « Conservées ».
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="reason">Raison symbolique (journal).</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
    public async Task RefreshAsync(int slot, string reason, CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_identity.IsAvailable || _directory.Slots.Scope(slot) is null)
            {
                return;
            }

            await _registries.For(slot).FlushAsync(cancellationToken).ConfigureAwait(false);
            var children = await _host.RefreshKeptAsync(slot, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Conservation ({Reason}) : emplacement {Slot}, {Count} éléments", reason, slot, children);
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
    /// Élagage quotidien des registres (ADR-002 §3 point 5), puis récréation des éléments manquants.
    /// </summary>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
    public async Task PruneAndRefreshAsync(CancellationToken cancellationToken)
    {
        if (_settings is { Enabled: false } || !_identity.IsAvailable)
        {
            return;
        }

        var now = _time.GetUtcNow();
        foreach (var info in _directory.Slots.Snapshot().Where(s => s.State == SlotState.Assigned))
        {
            var slot = info.Slot;
            var registry = _registries.For(slot);
            if (registry.Claims.Count == 0 || _directory.Slots.Scope(slot) is not { } scope || _host.FindOwner(slot) is not { } owner)
            {
                continue;
            }

            foreach (var claimId in registry.Claims)
            {
                var activity = _host.GetActivity(_host.GetVideoId(slot, _identity.GetSlotItemExternalId(scope, claimId)), owner, now - PlayedWindow);
                var keep = activity is { } a
                    ? a.Keep
                    : registry.LastActivity(claimId) is { } last && now - last < PlayedWindow; // absent de la base
                if (!keep)
                {
                    registry.Remove(claimId);
                }
            }

            await registry.FlushAsync(cancellationToken).ConfigureAwait(false);
            await RefreshAsync(slot, "daily", cancellationToken).ConfigureAwait(false);
        }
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
            if (item is null || item.IsFolder || _directory.SlotOfChannel(item.ChannelId) is not { } slot)
            {
                return;
            }

            var data = e.UserData;
            Track(
                slot,
                e.UserId,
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
            if (item is null || item.IsFolder || _directory.SlotOfChannel(item.ChannelId) is not { } slot)
            {
                return;
            }

            OnRemoved(slot, item.ExternalId, item.ProviderIds.GetValueOrDefault(ClaimMapper.ProviderKey));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Conservation : événement de suppression ignoré ({ErrorType})", ex.GetType().Name);
        }
    }
}
