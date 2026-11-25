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
/// Fournit les Id externes non calculables sans la clé d'identité (constat M3).
/// </summary>
public interface IItemIdentityProvider
{
    /// <summary>
    /// Gets a value indicating whether la clé d'identité est chargée et cohérente. Faux : le canal et la recherche sont
    /// désactivés jusqu'à l'intervention de l'administrateur (jamais de régénération silencieuse, qui changerait tous
    /// les Id).
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Calcule l'Id externe d'une vidéo.
    /// </summary>
    /// <param name="claimId">Identifiant du claim.</param>
    /// <returns>L'Id externe.</returns>
    /// <exception cref="InvalidOperationException">Clé d'identité indisponible.</exception>
    string GetItemExternalId(string claimId);

    /// <summary>
    /// Calcule l'Id Jellyfin d'un dossier créé par le plugin (<c>retention</c>), non calculable sans la clé.
    /// </summary>
    /// <param name="folderName">Nom logique du dossier.</param>
    /// <returns>L'Id du dossier.</returns>
    /// <exception cref="InvalidOperationException">Clé d'identité indisponible.</exception>
    Guid GetFolderId(string folderName);

    /// <summary>
    /// Calcule l'Id externe d'une vidéo dans un canal privé.
    /// </summary>
    /// <param name="scope">Portée de l'emplacement (<see cref="ItemIdentity.SlotScope"/>).</param>
    /// <param name="claimId">Identifiant du claim.</param>
    /// <returns>L'Id externe.</returns>
    /// <exception cref="InvalidOperationException">Clé d'identité indisponible.</exception>
    string GetSlotItemExternalId(string scope, string claimId);

    /// <summary>
    /// Calcule l'Id externe d'un dossier d'un canal privé.
    /// </summary>
    /// <param name="scope">Portée de l'emplacement.</param>
    /// <param name="folderKey">Clé logique du dossier.</param>
    /// <returns>L'Id externe.</returns>
    /// <exception cref="InvalidOperationException">Clé d'identité indisponible.</exception>
    string GetSlotFolderExternalId(string scope, string folderKey);
}

/// <summary>
/// Implémentation adossée à <see cref="IPluginKeyStore"/> (clé <c>identity</c>) avec les contrôles de l'ADR-002 §1 a :
/// <list type="bullet">
/// <item>clé absente, aucun élément au format actuel, aucune valeur de contrôle : première installation, clé créée et
/// valeur de contrôle écrite ;</item>
/// <item>clé absente alors que des éléments au format actuel existent ou qu'une valeur de contrôle est configurée
/// (restauration) : canal désactivé, aucune création ;</item>
/// <item>clé illisible, valeur de contrôle différente, ou Id d'un échantillon de 5 éléments incohérent : canal désactivé ;</item>
/// <item>clé présente et cohérente sans valeur de contrôle (mise à jour depuis un lot antérieur) : valeur écrite.</item>
/// </list>
/// Seuls les éléments au format actuel comptent (32 hexadécimaux) : les éléments du prototype (<c>claim_id</c> de 40
/// hexadécimaux) ne déclenchent aucune alerte et sont purgés au listage suivant. Les contrôles s'exécutent
/// paresseusement, au premier usage (la base peut ne pas être prête à la construction du canal) ; une base illisible
/// n'est jamais prise pour une base vide.
/// </summary>
public sealed class ItemIdentityProvider : IItemIdentityProvider, IItemIdentityVerifier, IIdentityKeyAdministration
{
    /// <summary>Nom de la clé dans le magasin.</summary>
    public const string KeyName = "identity";

    /// <summary>Taille de l'échantillon de cohérence (ADR-002 §1 a).</summary>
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
    /// <param name="keyStore">Magasin de clés.</param>
    /// <param name="census">Recensement des éléments en base.</param>
    /// <param name="configuration">Configuration (valeur de contrôle).</param>
    /// <param name="errors">Erreurs récentes (page d'administration).</param>
    /// <param name="logger">Journal.</param>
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

    /// <summary>Gets la raison de la désactivation (null si disponible ou pas encore contrôlée). Aucune donnée secrète.</summary>
    public string? DisabledReason => Ensure().Reason;

    /// <inheritdoc />
    public string GetItemExternalId(string claimId)
    {
        if (Ensure().Key is not { } key)
        {
            throw new InvalidOperationException("Clé d'identité Odysee indisponible.");
        }

        return ItemIdentity.ComputeItemExternalId(key, claimId);
    }

    /// <inheritdoc />
    public Guid GetFolderId(string folderName)
    {
        if (Ensure().Key is not { } key)
        {
            throw new InvalidOperationException("Clé d'identité Odysee indisponible.");
        }

        return ItemIdentity.ComputeFolderGuid(key, folderName);
    }

    /// <inheritdoc />
    public string GetSlotItemExternalId(string scope, string claimId)
    {
        if (Ensure().Key is not { } key)
        {
            throw new InvalidOperationException("Clé d'identité Odysee indisponible.");
        }

        return ItemIdentity.ComputeSlotItemExternalId(key, scope, claimId);
    }

    /// <inheritdoc />
    public string GetSlotFolderExternalId(string scope, string folderKey)
    {
        if (Ensure().Key is not { } key)
        {
            throw new InvalidOperationException("Clé d'identité Odysee indisponible.");
        }

        return ItemIdentity.ComputeSlotFolderExternalId(key, scope, folderKey);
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

        // Folder of the channel in « Channels » or its sub-folder in « Subscriptions » (v0.3.0): both carry the claim_id.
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
            _logger.LogWarning("Nouvelle clé d'identité Odysee acceptée par l'administrateur : canal réactivé, anciens éléments orphelins.");
            _errors.Record(OdyseeCapability.Catalog, "identity-key", "admin.reset", "nouvelle clé d'identité acceptée par l'administrateur");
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
                // Base pas prête ou illisible : jamais prise pour une base vide (ce qui autoriserait une nouvelle clé).
                _logger.LogWarning("Recensement des éléments Odysee impossible ({ErrorType}) : contrôles de la clé d'identité reportés.", ex.GetType().Name);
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
            return Disable("clé d'identité absente alors que des éléments Odysee ou une valeur de contrôle existent (restauration ?) ; aucune nouvelle clé n'est créée");
        }

        var result = _keyStore.GetOrCreateKey(KeyName, CorruptKeyPolicy.Fail);
        if (result.Key is not { } memory)
        {
            return Disable("clé d'identité illisible (" + result.Status + ") ; fichier laissé en place, aucune régénération");
        }

        var key = memory.ToArray();
        var expected = ItemIdentity.ComputeCheckValue(key);
        if (configured.Length > 0 && !FixedTimeEquals(configured, expected))
        {
            return Disable("la valeur de contrôle de la clé d'identité ne correspond pas : clé restaurée ou remplacée");
        }

        // Clé acceptée par une réinitialisation explicite : les éléments de l'ancienne clé encore en base (en attente de
        // purge) sont attendus ; l'échantillon ne désactive plus le canal tant que cette même clé est en place.
        var acceptedReset = configured.Length > 0
            && FixedTimeEquals(_configuration.Current.IdentityResetAcceptedValue ?? string.Empty, expected);

        foreach (var item in acceptedReset ? Enumerable.Empty<StoredOdyseeItem>() : stored.Where(i => i.ClaimId is not null && ClaimAccessGuard.IsClaimId(i.ClaimId)).Take(SampleSize))
        {
            // Élément v0.1.0 (canal partagé) : formule sans portée ; élément d'un canal privé : une des générations
            // récentes de son emplacement (une purge manquée laisse des lignes d'une génération antérieure).
            var matches = item.Scopes is null
                ? FixedTimeEquals(item.ExternalId, ItemIdentity.ComputeItemExternalId(key, item.ClaimId!))
                : item.Scopes.Any(scope => FixedTimeEquals(item.ExternalId, ItemIdentity.ComputeSlotItemExternalId(key, scope, item.ClaimId!)));
            if (!matches)
            {
                return Disable("la clé d'identité ne correspond pas aux éléments Odysee en base");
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
        _logger.LogError("Canal et recherche Odysee désactivés : {Reason}.", reason);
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
