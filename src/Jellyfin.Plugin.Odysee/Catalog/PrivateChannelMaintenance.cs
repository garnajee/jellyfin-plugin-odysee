using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Opérations de l'hôte de la maintenance des canaux privés, toutes par les API officielles (jamais d'écriture SQL).
/// </summary>
public interface IPrivateChannelMaintenanceHost
{
    /// <summary>Crée les entités des canaux (comme le premier <c>/Channels</c>).</summary>
    /// <returns>Une tâche.</returns>
    Task EnsureChannelEntitiesAsync();

    /// <summary>Donne le nom affiché « Odysee » à l'entité du canal d'un emplacement (nom verrouillé).</summary>
    /// <param name="channelId">Id du canal.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Vrai si l'entité a été renommée.</returns>
    Task<bool> EnsureDisplayNameAsync(Guid channelId, CancellationToken cancellationToken);

    /// <summary>Utilisateurs existants.</summary>
    /// <returns>Leurs Id.</returns>
    Guid[] GetUserIds();

    /// <summary>
    /// Indique si un canal contient encore des éléments en base (hors l'entité du canal elle-même).
    /// </summary>
    /// <param name="channelId">Id du canal.</param>
    /// <returns>Vrai s'il reste au moins un élément.</returns>
    bool HasChannelContent(Guid channelId);

    /// <summary>
    /// Supprime tous les éléments d'un canal (et, si demandé, l'entité du canal), comme la tâche de l'hôte qui nettoie
    /// les canaux désinstallés (<c>ChannelPostScanTask.CleanChannel</c>, L65-95, v12.4).
    /// </summary>
    /// <param name="channelId">Id du canal.</param>
    /// <param name="deleteChannel">Supprimer aussi l'entité du canal.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Le nombre d'éléments supprimés.</returns>
    int DeleteChannelContent(Guid channelId, bool deleteChannel, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the history playlist of a released slot (v0.3.0: the owner may still exist, e.g. a disabled user, so the
    /// host does not delete it), like <c>PlaylistManager.RemovePlaylistsAsync</c> (L575-600, v12.4).
    /// </summary>
    /// <param name="playlistId">Playlist recorded for the slot.</param>
    /// <returns>True if a playlist was deleted.</returns>
    bool DeletePlaylist(Guid playlistId);
}

/// <summary>Implémentation sur <see cref="ILibraryManager"/>, <see cref="IUserManager"/> et le gestionnaire de canaux.</summary>
public sealed class PrivateChannelMaintenanceHost : IPrivateChannelMaintenanceHost
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly PrivateChannelLister _lister;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrivateChannelMaintenanceHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="userManager">Utilisateurs.</param>
    /// <param name="lister">Gestionnaire de canaux (résolu à la demande).</param>
    public PrivateChannelMaintenanceHost(ILibraryManager libraryManager, IUserManager userManager, PrivateChannelLister lister)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _lister = lister;
    }

    /// <inheritdoc />
    public Task EnsureChannelEntitiesAsync() => _lister.EnsureChannelEntitiesAsync();

    /// <inheritdoc />
    public async Task<bool> EnsureDisplayNameAsync(Guid channelId, CancellationToken cancellationToken)
    {
        if (_libraryManager.GetItemById(channelId) is not Channel channel
            || (string.Equals(channel.Name, ItemIdentity.ChannelName, StringComparison.Ordinal) && channel.LockedFields.Contains(MetadataField.Name)))
        {
            return false;
        }

        // Renommage de l'entité (spike S1, VÉRIFIÉ : survit à « Actualiser les chaînes » et au redémarrage ; GetChannel
        // ne réécrit Name que s'il est vide, ChannelManager.cs L502-505). Nom verrouillé contre les fournisseurs.
        channel.Name = ItemIdentity.ChannelName;
        if (!channel.LockedFields.Contains(MetadataField.Name))
        {
            channel.LockedFields = channel.LockedFields.Append(MetadataField.Name).ToArray();
        }

        await _libraryManager.UpdateItemAsync(channel, channel.GetParent(), ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public Guid[] GetUserIds() => _userManager.GetUsers().Select(u => u.Id).ToArray();

    /// <inheritdoc />
    public bool HasChannelContent(Guid channelId)
        => channelId != Guid.Empty
           && _libraryManager.GetItemList(new InternalItemsQuery { ChannelIds = new[] { channelId }, Limit = 2 }).Any(i => i.Id != channelId);

    /// <inheritdoc />
    public bool DeletePlaylist(Guid playlistId)
    {
        if (playlistId == Guid.Empty || _libraryManager.GetItemById(playlistId) is not MediaBrowser.Controller.Playlists.Playlist playlist)
        {
            return false;
        }

        _libraryManager.DeleteItem(playlist, new DeleteOptions { DeleteFileLocation = false, DeleteFromExternalProvider = false }, playlist.GetParent(), false);
        return true;
    }

    /// <inheritdoc />
    public int DeleteChannelContent(Guid channelId, bool deleteChannel, CancellationToken cancellationToken)
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery { ChannelIds = new[] { channelId } });
        var deleted = 0;

        // Dossiers d'abord (suppression récursive de leurs enfants), puis les éléments restants.
        foreach (var item in items.OrderByDescending(i => i.IsFolder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Id == channelId || _libraryManager.GetItemById(item.Id) is not { } live)
            {
                continue;
            }

            _libraryManager.DeleteItem(live, new DeleteOptions { DeleteFileLocation = false }, false);
            deleted++;
        }

        if (deleteChannel && _libraryManager.GetItemById(channelId) is { } channel)
        {
            _libraryManager.DeleteItem(channel, new DeleteOptions { DeleteFileLocation = false }, false);
        }

        return deleted;
    }
}

/// <summary>
/// Maintenance des canaux privés (ADR-002 §9) :
/// <list type="bullet">
/// <item>migration unique v0.1.0 → v0.2.0 : suppression du canal partagé « Odysee », de ses éléments et de ses dossiers
/// sans parent (<c>retention:</c>, <c>search:</c>) par l'API de l'hôte, et du registre partagé ;</item>
/// <item>nom affiché « Odysee » des entités de canal (le nom de fournisseur reste opaque) ;</item>
/// <item>libération des emplacements des utilisateurs supprimés (événement, plus balayage de rattrapage) et PURGE de
/// leurs lignes avant toute réaffectation.</item>
/// </list>
/// </summary>
public sealed class PrivateChannelMaintenance : BackgroundService
{
    /// <summary>Période du balayage.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromMinutes(5);

    private readonly IPrivateChannelMaintenanceHost _host;
    private readonly PrivateChannelDirectory _directory;
    private readonly RetentionRegistries _registries;
    private readonly ISearchClaimSource _searches;
    private readonly IPluginConfigurationAccessor _configuration;
    private readonly ILogger<PrivateChannelMaintenance> _logger;
    private readonly TimeProvider _time;
    private readonly ChannelRegistries? _channels;
    private readonly RecentErrors? _errors;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PrivateChannelMaintenance"/> class.
    /// </summary>
    /// <param name="host">Opérations de l'hôte.</param>
    /// <param name="directory">Canaux privés.</param>
    /// <param name="registries">Registres de conservation.</param>
    /// <param name="searches">Recherches en mémoire.</param>
    /// <param name="configuration">Configuration (version de migration).</param>
    /// <param name="logger">Journal.</param>
    /// <param name="time">Horloge.</param>
    /// <param name="channels">Registres des chaînes (supprimés avec l'emplacement).</param>
    /// <param name="errors">Erreurs récentes (page d'administration).</param>
    public PrivateChannelMaintenance(
        IPrivateChannelMaintenanceHost host,
        PrivateChannelDirectory directory,
        RetentionRegistries registries,
        ISearchClaimSource searches,
        IPluginConfigurationAccessor configuration,
        ILogger<PrivateChannelMaintenance> logger,
        TimeProvider time,
        ChannelRegistries? channels = null,
        RecentErrors? errors = null)
    {
        _channels = channels;
        _errors = errors;
        _host = host;
        _directory = directory;
        _registries = registries;
        _searches = searches;
        _configuration = configuration;
        _logger = logger;
        _time = time;
    }

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _directory.Slots.SlotAssigned += OnSlotAssigned;
        _directory.Slots.SlotReleased += OnSlotReleased;
        ConnectLeftoverProbe();
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _directory.Slots.SlotAssigned -= OnSlotAssigned;
        _directory.Slots.SlotReleased -= OnSlotReleased;
        _directory.Slots.LeftoverProbe = null;
        await _stopping.CancelAsync().ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _stopping.Dispose();
        _gate.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// Branche la sonde des lignes restantes : un emplacement libre dont le canal contient encore des éléments repasse
    /// en purge au lieu d'être affecté (revue v0.2, M1). Canal non calculable : sonde en échec (aucune affectation).
    /// </summary>
    internal void ConnectLeftoverProbe()
        => _directory.Slots.LeftoverProbe = slot => _directory.ChannelId(slot) is var channelId && channelId != Guid.Empty
            ? _host.HasChannelContent(channelId)
            : throw new InvalidOperationException("Canal privé non calculable.");

    /// <summary>
    /// Libère l'emplacement d'un utilisateur supprimé et purge son canal (événement de l'hôte).
    /// </summary>
    /// <param name="userId">Utilisateur supprimé.</param>
    /// <returns>Une tâche.</returns>
    public async Task OnUserDeletedAsync(Guid userId)
    {
        if (_directory.Slots.Release(userId) is { } slot)
        {
            _logger.LogInformation("Utilisateur supprimé : emplacement {Slot} libéré", slot);
            await RunOnceAsync(_stopping.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Une passe de maintenance ; ne lève jamais (sauf annulation).
    /// </summary>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_directory.Slots.IsAvailable)
            {
                return;
            }

            await Step("migration", () => MigrateLegacyAsync(cancellationToken)).ConfigureAwait(false);
            await Step("release", () =>
            {
                var sweep = _directory.Slots.ReleaseMissing(_host.GetUserIds);
                foreach (var slot in sweep.Released)
                {
                    _logger.LogInformation("Propriétaire disparu : emplacement {Slot} libéré", slot);
                }

                if (sweep.Withheld > 0)
                {
                    // Aucune donnée personnelle : seulement un nombre.
                    _logger.LogWarning("Canaux Odysee privés : {Count} propriétaires introuvables d'un coup, aucune libération (à vérifier ; libération manuelle possible)", sweep.Withheld);
                    _errors?.Record(OdyseeCapability.Catalog, "slot-sweep", "release", sweep.Withheld.ToString(CultureInfo.InvariantCulture) + " private channel owners missing at once: no slot released");
                }

                return Task.CompletedTask;
            }).ConfigureAwait(false);
            await Step("disabled", () =>
            {
                ReleaseDisabled();
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            await Step("purge", () => PurgeReleasedAsync(cancellationToken)).ConfigureAwait(false);
            await Step("rename", () => RenameAsync(cancellationToken)).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Migration v0.1.0 → v0.2.0 (une fois) : suppression du canal partagé et du registre partagé.
    /// </summary>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
    internal Task MigrateLegacyAsync(CancellationToken cancellationToken)
    {
        if (_configuration.Current.UserChannelMigrationVersion >= PluginConfiguration.CurrentUserChannelMigrationVersion)
        {
            return Task.CompletedTask;
        }

        // Aucun fournisseur ne s'appelle plus « Odysee » : l'hôte ne liste plus ce canal (spike S1). Ses éléments, y
        // compris ceux des dossiers sans parent (même ChannelId), sont supprimés par l'API officielle.
        var deleted = _host.DeleteChannelContent(_directory.LegacyChannelId, deleteChannel: true, cancellationToken);
        var legacyRegistry = Path.Combine(_registries.Directory, RetentionRegistries.LegacyFileName);
        if (File.Exists(legacyRegistry))
        {
            File.Delete(legacyRegistry);
        }

        _configuration.SetUserChannelMigrationVersion(PluginConfiguration.CurrentUserChannelMigrationVersion);
        _logger.LogInformation("Migration vers les canaux Odysee privés : canal partagé v0.1.0 supprimé ({Count} éléments)", deleted);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), _time, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Period, _time);
            do
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Arrêt du serveur.
        }
    }

    /// <summary>
    /// Releases the slots of the users for whom the plugin is disabled (v0.3.0). An explicit administrator choice: outside
    /// the mass-departure guard of the sweep. Also catches a disable request saved before its release completed.
    /// </summary>
    /// <returns>The number of released slots.</returns>
    internal int ReleaseDisabled()
    {
        var released = 0;
        foreach (var userId in _configuration.Current.DisabledUserIds ?? Array.Empty<Guid>())
        {
            if (_directory.Slots.Release(userId) is not null)
            {
                released++;
            }
        }

        if (released > 0)
        {
            // Only a count: never a user Id.
            _logger.LogInformation("Odysee disabled for {Count} users: their private channels are released and purged", released);
        }

        return released;
    }

    private async Task PurgeReleasedAsync(CancellationToken cancellationToken)
    {
        foreach (var info in _directory.Slots.Snapshot().Where(s => s.State == SlotState.Purging))
        {
            // Le nouvel occupant ne doit jamais hériter des lignes de l'ancien : purge complète AVANT de rendre
            // l'emplacement affectable (sa génération, déjà incrémentée à la prochaine affectation, change aussi tous
            // les Id). Les playlists de l'utilisateur supprimé sont supprimées par l'hôte (UserController.cs L164).
            var deleted = _host.DeleteChannelContent(_directory.ChannelId(info.Slot), deleteChannel: false, cancellationToken);
            if (info.PlaylistId is { } playlist && _host.DeletePlaylist(playlist))
            {
                _logger.LogInformation("Slot {Slot}: Odysee history playlist deleted", info.Slot);
            }

            var retentionDeleted = await _registries.DeleteAsync(info.Slot, cancellationToken).ConfigureAwait(false);
            var channelsDeleted = _channels is null || await _channels.DeleteAsync(info.Slot, cancellationToken).ConfigureAwait(false);
            _searches.ForgetSlot(info.Slot);
            if (!retentionDeleted || !channelsDeleted)
            {
                // Jamais libéré tant qu'un registre de l'ancien occupant subsiste (revue v0.2, F2) : nouvel essai au
                // prochain passage.
                _logger.LogWarning("Emplacement {Slot} : registre non supprimé, purge à reprendre", info.Slot);
                continue;
            }

            _directory.Slots.CompletePurge(info.Slot);
            _logger.LogInformation("Emplacement {Slot} purgé ({Count} éléments) : de nouveau libre", info.Slot, deleted);
        }
    }

    private async Task RenameAsync(CancellationToken cancellationToken)
    {
        await _host.EnsureChannelEntitiesAsync().ConfigureAwait(false);
        var renamed = 0;
        foreach (var channelId in _directory.ChannelIds)
        {
            if (await _host.EnsureDisplayNameAsync(channelId, cancellationToken).ConfigureAwait(false))
            {
                renamed++;
            }
        }

        if (renamed > 0)
        {
            _logger.LogInformation("Canaux Odysee privés renommés « Odysee » : {Count}", renamed);
        }
    }

    private async Task Step(string name, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Maintenance des canaux Odysee privés ({Step}) en échec ({ErrorType})", name, ex.GetType().Name);
        }
    }

    private void OnSlotReleased(object? sender, SlotReleasedEventArgs e) => ScheduleRun();

    private void OnSlotAssigned(object? sender, SlotAssignedEventArgs e) => ScheduleRun();

    private void ScheduleRun()
    {
        // Quick pass outside the current request: rename the channel entity of a new user, or purge a released slot.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), _time, _stopping.Token).ConfigureAwait(false);
                await RunOnceAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Arrêt du serveur.
            }
        });
    }
}

/// <summary>
/// Consommateur de l'événement de suppression d'un utilisateur (<c>UserManager.cs</c> L415, publié par
/// <c>EventManager</c> qui résout <c>IEventConsumer&lt;T&gt;</c> dans le conteneur de l'hôte, <c>EventManager.cs</c>
/// L46-52, v12.4 ; l'abonnement par un plugin est à vérifier en conteneur). Un balayage périodique rattrape un
/// événement manqué.
/// </summary>
public sealed class UserDeletedConsumer : IEventConsumer<UserDeletedEventArgs>
{
    private readonly PrivateChannelMaintenance _maintenance;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserDeletedConsumer"/> class.
    /// </summary>
    /// <param name="maintenance">Maintenance des canaux privés.</param>
    public UserDeletedConsumer(PrivateChannelMaintenance maintenance) => _maintenance = maintenance;

    /// <inheritdoc />
    public Task OnEvent(UserDeletedEventArgs eventArgs)
    {
        ArgumentNullException.ThrowIfNull(eventArgs);
        return _maintenance.OnUserDeletedAsync(eventArgs.Argument.Id);
    }
}
