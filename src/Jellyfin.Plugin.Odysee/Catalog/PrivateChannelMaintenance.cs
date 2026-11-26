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
/// Host operations of the private channel maintenance, all through the official APIs (never SQL writes).
/// </summary>
public interface IPrivateChannelMaintenanceHost
{
    /// <summary>Creates the channel entities (like the first <c>/Channels</c>).</summary>
    /// <returns>A task.</returns>
    Task EnsureChannelEntitiesAsync();

    /// <summary>Gives the display name "Odysee" to the channel entity of a slot (locked name).</summary>
    /// <param name="channelId">Id of the channel.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>True if the entity was renamed.</returns>
    Task<bool> EnsureDisplayNameAsync(Guid channelId, CancellationToken cancellationToken);

    /// <summary>Existing users.</summary>
    /// <returns>Their Ids.</returns>
    Guid[] GetUserIds();

    /// <summary>
    /// Indicates whether a channel still contains items in the database (other than the channel entity itself).
    /// </summary>
    /// <param name="channelId">Id of the channel.</param>
    /// <returns>True if at least one item remains.</returns>
    bool HasChannelContent(Guid channelId);

    /// <summary>
    /// Deletes all the items of a channel (and, if requested, the channel entity), like the host task that cleans up
    /// uninstalled channels (<c>ChannelPostScanTask.CleanChannel</c>, L65-95, v12.4).
    /// </summary>
    /// <param name="channelId">Id of the channel.</param>
    /// <param name="deleteChannel">Also delete the channel entity.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The number of items deleted.</returns>
    int DeleteChannelContent(Guid channelId, bool deleteChannel, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the history playlist of a released slot (v0.3.0: the owner may still exist, e.g. a disabled user, so the
    /// host does not delete it), like <c>PlaylistManager.RemovePlaylistsAsync</c> (L575-600, v12.4), and also its folder on
    /// disk when that folder holds nothing but the playlist file (see <see cref="PrivateChannelMaintenanceHost.IsOwnPlaylistFolder"/>).
    /// </summary>
    /// <param name="playlistId">Playlist recorded for the slot.</param>
    /// <returns>True if a playlist was deleted.</returns>
    bool DeletePlaylist(Guid playlistId);
}

/// <summary>Implementation on <see cref="ILibraryManager"/>, <see cref="IUserManager"/> and the channel manager.</summary>
public sealed class PrivateChannelMaintenanceHost : IPrivateChannelMaintenanceHost
{
    private static readonly string[] _playlistImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".gif"];

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly PrivateChannelLister _lister;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrivateChannelMaintenanceHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Library.</param>
    /// <param name="userManager">Users.</param>
    /// <param name="lister">Channel manager (resolved on demand).</param>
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

        // Renaming the entity (spike S1, VERIFIED: survives "Refresh channels" and a restart; GetChannel
        // only rewrites Name if it is empty, ChannelManager.cs L502-505). Name locked against the providers.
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

        // R3 (v0.3.0 container validation): with DeleteFileLocation = false the former owner's "playlist.xml" stayed on
        // disk. The host deletes the item path (the playlist folder, recursively) only with DeleteFileLocation = true
        // (LibraryManager.DeleteItem L582-593, v12.4); it is asked to do so only for the playlist's own folder, inside the
        // host's playlists folder (PlaylistsFolder : BasePluginFolder, CollectionType playlists, PlaylistsFolder.cs L16-30).
        var parent = playlist.GetParent();
        var deleteFolder = playlist.IsFileProtocol && parent is BasePluginFolder { CollectionType: Jellyfin.Data.Enums.CollectionType.playlists }
            && IsOwnPlaylistFolder(playlist.Path, parent.Path);
        _libraryManager.DeleteItem(playlist, new DeleteOptions { DeleteFileLocation = deleteFolder, DeleteFromExternalProvider = false }, parent, false);
        return true;
    }

    /// <summary>
    /// Indicates whether a playlist path is a folder directly inside the playlists folder that contains nothing but
    /// <c>playlist.xml</c> and the playlist's own primary image (<see cref="IsPlaylistImageFile"/>, v0.4.2 channel
    /// thumbnail): only then may it be deleted with the playlist (never another playlist, never a user file, never a link).
    /// </summary>
    /// <param name="playlistPath">Path of the playlist item (a folder, <c>PlaylistManager.CreatePlaylist</c> L130-141, v12.4).</param>
    /// <param name="playlistsFolderPath">Path of the host's playlists folder.</param>
    /// <returns>True if the folder may be deleted.</returns>
    internal static bool IsOwnPlaylistFolder(string? playlistPath, string? playlistsFolderPath)
    {
        if (string.IsNullOrWhiteSpace(playlistPath) || string.IsNullOrWhiteSpace(playlistsFolderPath))
        {
            return false;
        }

        try
        {
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(playlistPath));
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(playlistsFolderPath));
            if (!Directory.Exists(folder)
                || !string.Equals(Path.GetDirectoryName(folder), root, StringComparison.Ordinal)
                || new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            return Directory.EnumerateFileSystemEntries(folder).All(entry =>
                File.Exists(entry)
                && !File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint)
                && (string.Equals(Path.GetFileName(entry), "playlist.xml", StringComparison.OrdinalIgnoreCase) || IsPlaylistImageFile(Path.GetFileName(entry))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Indicates whether a file name is one the host gives a playlist's primary image in its own folder:
    /// <c>folder.ext</c> (convention Legacy) or <c>poster.ext</c> (Compatible), with an extension of the formats the safe
    /// fetcher accepts (<c>ImageSaver.GetStandardSavePath</c>/<c>GetCompatibleSavePaths</c> v12.4, <c>ImageHeaderInspector</c>).
    /// </summary>
    /// <param name="fileName">File name.</param>
    /// <returns>True for a playlist image name.</returns>
    internal static bool IsPlaylistImageFile(string? fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        return (string.Equals(stem, "folder", StringComparison.OrdinalIgnoreCase) || string.Equals(stem, "poster", StringComparison.OrdinalIgnoreCase))
            && _playlistImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public int DeleteChannelContent(Guid channelId, bool deleteChannel, CancellationToken cancellationToken)
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery { ChannelIds = new[] { channelId } });
        var deleted = 0;

        // Folders first (recursive deletion of their children), then the remaining items.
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
/// Private channel maintenance (ADR-002 §9):
/// <list type="bullet">
/// <item>one-time v0.1.0 -> v0.2.0 migration: deletion of the shared "Odysee" channel, its items and its folders
/// without a parent (<c>retention:</c>, <c>search:</c>) through the host API, and of the shared registry;</item>
/// <item>"Odysee" display name of the channel entities (the provider name stays opaque);</item>
/// <item>release of the slots of deleted users (event, plus a catch-up sweep) and PURGE of
/// their rows before any reassignment.</item>
/// </list>
/// </summary>
public sealed class PrivateChannelMaintenance : BackgroundService
{
    /// <summary>Period of the sweep.</summary>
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
    /// <param name="host">Host operations.</param>
    /// <param name="directory">Private channels.</param>
    /// <param name="registries">Retention registries.</param>
    /// <param name="searches">In-memory searches.</param>
    /// <param name="configuration">Configuration (migration version).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="time">Clock.</param>
    /// <param name="channels">Channel registries (deleted with the slot).</param>
    /// <param name="errors">Recent errors (administration page).</param>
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
    /// Plugs in the remaining-rows probe: a free slot whose channel still contains items goes back to
    /// purging instead of being assigned (review v0.2, M1). Channel not computable: probe fails (no assignment).
    /// </summary>
    internal void ConnectLeftoverProbe()
        => _directory.Slots.LeftoverProbe = slot => _directory.ChannelId(slot) is var channelId && channelId != Guid.Empty
            ? _host.HasChannelContent(channelId)
            : throw new InvalidOperationException("Private channel not computable.");

    /// <summary>
    /// Releases the slot of a deleted user and purges their channel (host event).
    /// </summary>
    /// <param name="userId">Deleted user.</param>
    /// <returns>A task.</returns>
    public async Task OnUserDeletedAsync(Guid userId)
    {
        if (_directory.Slots.Release(userId) is { } slot)
        {
            _logger.LogInformation("User deleted: slot {Slot} released", slot);
            await RunOnceAsync(_stopping.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One maintenance pass; never throws (except on cancellation).
    /// </summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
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
                    _logger.LogInformation("Owner gone: slot {Slot} released", slot);
                }

                if (sweep.Withheld > 0)
                {
                    // No personal data: only a number.
                    _logger.LogWarning("Private Odysee channels: {Count} owners not found at once, no release (to be checked; manual release possible)", sweep.Withheld);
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
    /// v0.1.0 -> v0.2.0 migration (once): deletion of the shared channel and the shared registry.
    /// </summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
    internal Task MigrateLegacyAsync(CancellationToken cancellationToken)
    {
        if (_configuration.Current.UserChannelMigrationVersion >= PluginConfiguration.CurrentUserChannelMigrationVersion)
        {
            return Task.CompletedTask;
        }

        // No provider is named "Odysee" any more: the host no longer lists this channel (spike S1). Its items, including
        // those of the folders without a parent (same ChannelId), are deleted through the official API.
        var deleted = _host.DeleteChannelContent(_directory.LegacyChannelId, deleteChannel: true, cancellationToken);
        var legacyRegistry = Path.Combine(_registries.Directory, RetentionRegistries.LegacyFileName);
        if (File.Exists(legacyRegistry))
        {
            File.Delete(legacyRegistry);
        }

        _configuration.SetUserChannelMigrationVersion(PluginConfiguration.CurrentUserChannelMigrationVersion);
        _logger.LogInformation("Migration to private Odysee channels: shared v0.1.0 channel deleted ({Count} items)", deleted);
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
            // Server shutdown.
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
            // The new occupant must never inherit the rows of the former one: full purge BEFORE making
            // the slot assignable (its generation, already incremented at the next assignment, also changes all
            // the Ids). The playlists of the deleted user are deleted by the host (UserController.cs L164).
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
                // Never released while a registry of the former occupant remains (review v0.2, F2): retry at the
                // next pass.
                _logger.LogWarning("Slot {Slot}: registry not deleted, purge to be resumed", info.Slot);
                continue;
            }

            _directory.Slots.CompletePurge(info.Slot);
            _logger.LogInformation("Slot {Slot} purged ({Count} items): free again", info.Slot, deleted);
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
            _logger.LogInformation("Private Odysee channels renamed \"Odysee\": {Count}", renamed);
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
            _logger.LogWarning("Private Odysee channels maintenance ({Step}) failed ({ErrorType})", name, ex.GetType().Name);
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
                // Server shutdown.
            }
        });
    }
}

/// <summary>
/// Consumer of the user deletion event (<c>UserManager.cs</c> L415, published by
/// <c>EventManager</c>, which resolves <c>IEventConsumer&lt;T&gt;</c> in the host container, <c>EventManager.cs</c>
/// L46-52, v12.4; subscription by a plugin is to be verified in a container). A periodic sweep catches up a
/// missed event.
/// </summary>
public sealed class UserDeletedConsumer : IEventConsumer<UserDeletedEventArgs>
{
    private readonly PrivateChannelMaintenance _maintenance;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserDeletedConsumer"/> class.
    /// </summary>
    /// <param name="maintenance">Private channel maintenance.</param>
    public UserDeletedConsumer(PrivateChannelMaintenance maintenance) => _maintenance = maintenance;

    /// <inheritdoc />
    public Task OnEvent(UserDeletedEventArgs eventArgs)
    {
        ArgumentNullException.ThrowIfNull(eventArgs);
        return _maintenance.OnUserDeletedAsync(eventArgs.Argument.Id);
    }
}
