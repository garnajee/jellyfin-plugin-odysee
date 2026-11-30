using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Provides the external Ids that cannot be computed without the identity key (finding M3).
/// </summary>
public interface IItemIdentityProvider
{
    /// <summary>
    /// Gets a value indicating whether the identity key is loaded and consistent. False: the channel and the search are
    /// disabled until the administrator intervenes (never a silent regeneration, which would change all
    /// the Ids).
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Computes the external Id of a video.
    /// </summary>
    /// <param name="claimId">Claim identifier.</param>
    /// <returns>The external Id.</returns>
    /// <exception cref="InvalidOperationException">Identity key unavailable.</exception>
    string GetItemExternalId(string claimId);

    /// <summary>
    /// Computes the Jellyfin Id of a folder created by the plugin (<c>retention</c>), not computable without the key.
    /// </summary>
    /// <param name="folderName">Logical name of the folder.</param>
    /// <returns>The Id of the folder.</returns>
    /// <exception cref="InvalidOperationException">Identity key unavailable.</exception>
    Guid GetFolderId(string folderName);

    /// <summary>
    /// Computes the external Id of a video in a private channel.
    /// </summary>
    /// <param name="scope">Slot scope (<see cref="ItemIdentity.SlotScope"/>).</param>
    /// <param name="claimId">Claim identifier.</param>
    /// <returns>The external Id.</returns>
    /// <exception cref="InvalidOperationException">Identity key unavailable.</exception>
    string GetSlotItemExternalId(string scope, string claimId);

    /// <summary>
    /// Computes the external Id of a folder of a private channel.
    /// </summary>
    /// <param name="scope">Slot scope.</param>
    /// <param name="folderKey">Logical key of the folder.</param>
    /// <returns>The external Id.</returns>
    /// <exception cref="InvalidOperationException">Identity key unavailable.</exception>
    string GetSlotFolderExternalId(string scope, string folderKey);

    /// <summary>
    /// Computes the opaque folder name of a playlist created by the plugin (<see cref="ItemIdentity.ComputePlaylistFolderName"/>).
    /// </summary>
    /// <param name="scope">Slot scope.</param>
    /// <param name="playlistKey">Logical key of the playlist.</param>
    /// <returns>The folder name.</returns>
    /// <exception cref="InvalidOperationException">Identity key unavailable.</exception>
    string GetPlaylistFolderName(string scope, string playlistKey);
}

/// <summary>
/// Implementation backed by <see cref="IPluginKeyStore"/> (<c>identity</c> key) with the checks of ADR-002 §1 a:
/// <list type="bullet">
/// <item>key absent, no item in the current format, no check value: first installation, key created and
/// check value written;</item>
/// <item>key absent while items in the current format exist or a check value is configured
/// (restore): channel disabled, nothing created;</item>
/// <item>key unreadable, different check value, or Id of a 5-item sample inconsistent: channel disabled;</item>
/// <item>key present and consistent without a check value (update from an earlier batch): value written.</item>
/// </list>
/// Only items in the current format count (32 hexadecimal characters): prototype items (<c>claim_id</c> of 40
/// hexadecimal characters) trigger no alert and are purged at the next listing. The checks run
/// lazily, on first use (the database may not be ready when the channel is constructed); an unreadable database
/// is never mistaken for an empty one.
/// </summary>
public sealed class ItemIdentityProvider : IItemIdentityProvider, IItemIdentityVerifier, IIdentityKeyAdministration
{
    /// <summary>Name of the key in the store.</summary>
    public const string KeyName = "identity";

    /// <summary>Size of the consistency sample (ADR-002 §1 a).</summary>
    public const int SampleSize = 5;

    private const int CensusLimit = 2_500;

    private readonly IPluginKeyStore _keyStore;
    private readonly IOdyseeItemCensus _census;
    private readonly IPluginConfigurationAccessor _configuration;
    private readonly RecentErrors _errors;
    private readonly ILogger<ItemIdentityProvider> _logger;
    private readonly object _lock = new();
    private State? _state;

    /// <summary>
    /// Initializes a new instance of the <see cref="ItemIdentityProvider"/> class.
    /// </summary>
    /// <param name="keyStore">Key store.</param>
    /// <param name="census">Census of the items in the database.</param>
    /// <param name="configuration">Configuration (check value).</param>
    /// <param name="errors">Recent errors (administration page).</param>
    /// <param name="logger">Logger.</param>
    public ItemIdentityProvider(
        IPluginKeyStore keyStore,
        IOdyseeItemCensus census,
        IPluginConfigurationAccessor configuration,
        RecentErrors errors,
        ILogger<ItemIdentityProvider> logger)
    {
        _keyStore = keyStore ?? throw new ArgumentNullException(nameof(keyStore));
        _census = census ?? throw new ArgumentNullException(nameof(census));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _errors = errors ?? throw new ArgumentNullException(nameof(errors));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public bool IsAvailable => Ensure().Key is not null;

    /// <summary>Gets the reason for the deactivation (null if available or not yet checked). No secret data.</summary>
    public string? DisabledReason => Ensure().Reason;

    /// <inheritdoc />
    public string GetItemExternalId(string claimId)
    {
        if (Ensure().Key is not { } key)
        {
            throw new InvalidOperationException("Odysee identity key unavailable.");
        }

        return ItemIdentity.ComputeItemExternalId(key, claimId);
    }

    /// <inheritdoc />
    public Guid GetFolderId(string folderName)
    {
        if (Ensure().Key is not { } key)
        {
            throw new InvalidOperationException("Odysee identity key unavailable.");
        }

        return ItemIdentity.ComputeFolderGuid(key, folderName);
    }

    /// <inheritdoc />
    public string GetSlotItemExternalId(string scope, string claimId)
    {
        if (Ensure().Key is not { } key)
        {
            throw new InvalidOperationException("Odysee identity key unavailable.");
        }

        return ItemIdentity.ComputeSlotItemExternalId(key, scope, claimId);
    }

    /// <inheritdoc />
    public string GetSlotFolderExternalId(string scope, string folderKey)
    {
        if (Ensure().Key is not { } key)
        {
            throw new InvalidOperationException("Odysee identity key unavailable.");
        }

        return ItemIdentity.ComputeSlotFolderExternalId(key, scope, folderKey);
    }

    /// <inheritdoc />
    public string GetPlaylistFolderName(string scope, string playlistKey)
    {
        if (Ensure().Key is not { } key)
        {
            throw new InvalidOperationException("Odysee identity key unavailable.");
        }

        return ItemIdentity.ComputePlaylistFolderName(key, scope, playlistKey);
    }

    /// <inheritdoc />
    public bool IsAuthentic(string? externalId, string? claimId, string scope)
    {
        if (string.IsNullOrEmpty(externalId) || string.IsNullOrEmpty(scope) || !ClaimAccessGuard.IsClaimId(claimId) || Ensure().Key is not { } key)
        {
            return false;
        }

        return FixedTimeEquals(externalId, ItemIdentity.ComputeSlotItemExternalId(key, scope, claimId!));
    }

    /// <inheritdoc />
    public bool IsAuthentic(string? externalId, string? claimId)
    {
        if (string.IsNullOrEmpty(externalId) || !ClaimAccessGuard.IsClaimId(claimId) || Ensure().Key is not { } key)
        {
            return false;
        }

        return FixedTimeEquals(externalId, ItemIdentity.ComputeItemExternalId(key, claimId!));
    }

    /// <inheritdoc />
    public bool IsAuthenticChannelFolder(string? externalId, string? channelClaimId, string scope)
    {
        if (string.IsNullOrEmpty(externalId) || string.IsNullOrEmpty(scope) || !ClaimAccessGuard.IsClaimId(channelClaimId) || Ensure().Key is not { } key)
        {
            return false;
        }

        // Folder of the channel in "Channels" or its sub-folder in "Subscriptions" (v0.3.0): both carry the claim_id.
        return FixedTimeEquals(externalId, ItemIdentity.ComputeSlotFolderExternalId(key, scope, ItemIdentity.CreatorFolderKey(channelClaimId!)))
            | FixedTimeEquals(externalId, ItemIdentity.ComputeSlotFolderExternalId(key, scope, ItemIdentity.SubscriptionFolderKey(channelClaimId!)));
    }

    /// <inheritdoc />
    public bool IsAuthenticSlotFolder(string? externalId, string scope, string folderKey)
    {
        if (string.IsNullOrEmpty(externalId) || string.IsNullOrEmpty(scope) || string.IsNullOrEmpty(folderKey) || Ensure().Key is not { } key)
        {
            return false;
        }

        return FixedTimeEquals(externalId, ItemIdentity.ComputeSlotFolderExternalId(key, scope, folderKey));
    }

    /// <inheritdoc />
    public IdentityKeyStatus GetStatus()
    {
        var state = Ensure();
        return new IdentityKeyStatus(state.Key is not null, state.Key is null && state.Reason is null, state.Reason);
    }

    /// <inheritdoc />
    public IdentityResetOutcome AcceptNewKey()
    {
        lock (_lock)
        {
            var state = Ensure();
            if (state.Key is not null)
            {
                return IdentityResetOutcome.NotNeeded;
            }

            if (state.Reason is null)
            {
                return IdentityResetOutcome.NotReady;
            }

            var replaced = _keyStore.ReplaceKey(KeyName);
            if (replaced.Key is not { } memory)
            {
                return IdentityResetOutcome.Failed;
            }

            var key = memory.ToArray();
            _configuration.AcceptIdentityReset(ItemIdentity.ComputeCheckValue(key));
            _state = new State(key, null);
            _logger.LogWarning("New Odysee identity key accepted by the administrator: channel re-enabled, former items orphaned.");
            _errors.Record(OdyseeCapability.Catalog, "identity-key", "admin.reset", "new identity key accepted by the administrator");
            return IdentityResetOutcome.Accepted;
        }
    }

    private State Ensure()
    {
        lock (_lock)
        {
            if (_state is not null)
            {
                return _state;
            }

            IReadOnlyList<StoredOdyseeItem> stored;
            try
            {
                stored = _census.GetStoredItems(CensusLimit).Where(i => ItemIdentity.IsKeyedExternalId(i.ExternalId)).ToList();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Database not ready or unreadable: never mistaken for an empty one (which would allow a new key).
                _logger.LogWarning("Odysee item census failed ({ErrorType}); identity key checks postponed.", ex.GetType().Name);
                return State.Pending;
            }

            _state = Evaluate(stored);
            return _state;
        }
    }

    private State Evaluate(IReadOnlyList<StoredOdyseeItem> stored)
    {
        var configured = _configuration.Current.IdentityCheckValue ?? string.Empty;
        var exists = _keyStore.KeyFileExists(KeyName);

        if (!exists && (stored.Count > 0 || configured.Length > 0))
        {
            return Disable("identity key absent while Odysee items or a check value exist (restore?); no new key is created");
        }

        var result = _keyStore.GetOrCreateKey(KeyName, CorruptKeyPolicy.Fail);
        if (result.Key is not { } memory)
        {
            return Disable("identity key unreadable (" + result.Status + "); file left in place, no regeneration");
        }

        var key = memory.ToArray();
        var expected = ItemIdentity.ComputeCheckValue(key);
        if (configured.Length > 0 && !FixedTimeEquals(configured, expected))
        {
            return Disable("the check value of the identity key does not match: key restored or replaced");
        }

        // Key accepted by an explicit reset: the items of the old key still in the database (awaiting
        // purge) are expected; the sample no longer disables the channel as long as that same key is in place.
        var acceptedReset = configured.Length > 0
            && FixedTimeEquals(_configuration.Current.IdentityResetAcceptedValue ?? string.Empty, expected);

        foreach (var item in acceptedReset ? Enumerable.Empty<StoredOdyseeItem>() : stored.Where(i => i.ClaimId is not null && ClaimAccessGuard.IsClaimId(i.ClaimId)).Take(SampleSize))
        {
            // v0.1.0 item (shared channel): formula without scope; private channel item: one of the recent
            // generations of its slot (a missed purge leaves rows of an earlier generation).
            var matches = item.Scopes is null
                ? FixedTimeEquals(item.ExternalId, ItemIdentity.ComputeItemExternalId(key, item.ClaimId!))
                : item.Scopes.Any(scope => FixedTimeEquals(item.ExternalId, ItemIdentity.ComputeSlotItemExternalId(key, scope, item.ClaimId!)));
            if (!matches)
            {
                return Disable("the identity key does not match the Odysee items in the database");
            }
        }

        if (configured.Length == 0)
        {
            _configuration.SetIdentityCheckValue(expected);
        }

        return new State(key, null);
    }

    private State Disable(string reason)
    {
        _logger.LogError("Odysee channel and search disabled: {Reason}.", reason);
        _errors.Record(OdyseeCapability.Catalog, "identity-key", "startup", reason);
        return new State(null, reason);
    }

    private static bool FixedTimeEquals(string left, string right)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private sealed record State(byte[]? Key, string? Reason)
    {
        public static readonly State Pending = new(null, null);
    }
}
