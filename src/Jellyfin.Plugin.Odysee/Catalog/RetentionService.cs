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
/// Per-slot retention (ADR-002 §3, §9): feeds the slot registry from the data of the owner only
/// (read-only: never writes to UserData), then, when a retained item disappears (dropped out
/// of Trending, expired search), recreates it as a background task under the "Kept" folder of the private channel, after a
/// 30 s debounce. Never a reentrant call from <c>GetChannelItems</c> (global channel lock). A daily
/// pass prunes the registries and catches up missed events.
/// </summary>
public sealed class RetentionService : BackgroundService
{
    /// <summary>Debounce after a deletion (ADR-002 §3 point 4).</summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(30);

    /// <summary>Period of the pruning pass.</summary>
    public static readonly TimeSpan DailyPeriod = TimeSpan.FromDays(1);

    /// <summary>Window during which a "watched" mark justifies retention (ADR-002 §3 point 5).</summary>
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
    private readonly HistoryResyncSignal? _history;

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionService"/> class.
    /// </summary>
    /// <param name="registries">Registries per slot.</param>
    /// <param name="host">Host operations.</param>
    /// <param name="identity">Identity.</param>
    /// <param name="verifier">Identity verifier.</param>
    /// <param name="libraryManager">Library (deletion event).</param>
    /// <param name="userDataManager">User data (save event).</param>
    /// <param name="directory">Private channels.</param>
    /// <param name="errors">Recent errors.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="time">Clock.</param>
    /// <param name="settings">Settings (general switch).</param>
    /// <param name="history">History resynchronization, requested after each "Kept" listing (recreated videos).</param>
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
        IOdyseeSettings? settings = null,
        HistoryResyncSignal? history = null)
        : this(registries, host, identity, verifier, libraryManager, userDataManager, directory, errors, logger, time, null, settings, history)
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
        IOdyseeSettings? settings = null,
        HistoryResyncSignal? history = null)
    {
        _history = history;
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

    /// <summary>Gets the last scheduled recreation (tests).</summary>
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
    /// Records the owner's activity on an item of their channel (<c>UserDataSaved</c> event).
    /// </summary>
    /// <param name="slot">Slot of the item's channel.</param>
    /// <param name="userId">User whose data changed.</param>
    /// <param name="externalId">External Id of the item.</param>
    /// <param name="claimId">Value of <c>ProviderIds["Odysee"]</c>.</param>
    /// <param name="resumable">Playback in progress.</param>
    /// <param name="played">Watched.</param>
    /// <param name="favorite">Jellyfin favorite.</param>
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
            _logger.LogDebug("Retention registry of slot {Slot}: one claim added", slot);
        }

        _ = Task.Run(() => registry.FlushAsync(CancellationToken.None));
    }

    /// <summary>
    /// Schedules the recreation after the deletion of a retained item (30 s debounce per slot).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="externalId">External Id of the deleted item.</param>
    /// <param name="claimId">Value of <c>ProviderIds["Odysee"]</c>.</param>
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

        // Background task: never a synchronous or reentrant call from the event (global channel lock).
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
                // Server shutdown.
            }
        });
    }

    /// <summary>
    /// Recreates the missing retained items of a slot: listing of the "Kept" folder.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="reason">Symbolic reason (log).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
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
            _logger.LogInformation("Retention ({Reason}): slot {Slot}, {Count} items", reason, slot, children);

            // A recreated video (same Id) was removed from the history playlist when it was deleted, and the host raises
            // no library event for channel items: the history is resynchronized explicitly (O2).
            _history?.Request(slot);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Retention failed ({ErrorType})", ex.GetType().Name);
            _errors.Record(OdyseeCapability.Catalog, "retention", reason, "Retention failed: " + ex.GetType().Name);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// Daily pruning of the registries (ADR-002 §3 point 5), then recreation of the missing items.
    /// </summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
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
                    : registry.LastActivity(claimId) is { } last && now - last < PlayedWindow; // absent from the database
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
            await _delay(TimeSpan.FromMinutes(10), stoppingToken).ConfigureAwait(false); // lets the server finish starting
            do
            {
                await PruneAndRefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Server shutdown.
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
            _logger.LogWarning("Retention: user data event ignored ({ErrorType})", ex.GetType().Name);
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
            _logger.LogWarning("Retention: deletion event ignored ({ErrorType})", ex.GetType().Name);
        }
    }
}
