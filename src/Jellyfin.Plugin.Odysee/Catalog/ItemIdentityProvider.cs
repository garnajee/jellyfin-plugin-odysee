using System;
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
    /// Gets a value indicating whether la clé d'identité est chargée. Faux : le canal et la recherche sont désactivés
    /// jusqu'à l'intervention de l'administrateur (jamais de régénération silencieuse, qui changerait tous les Id).
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Calcule l'Id externe d'une vidéo.
    /// </summary>
    /// <param name="claimId">Identifiant du claim.</param>
    /// <returns>L'Id externe.</returns>
    /// <exception cref="InvalidOperationException">Clé d'identité indisponible.</exception>
    string GetItemExternalId(string claimId);
}

/// <summary>
/// Implémentation adossée à <see cref="IPluginKeyStore"/> (clé <c>identity</c>, chargée une seule fois, à la
/// construction du singleton, c'est-à-dire au démarrage du serveur avec le canal).
/// </summary>
public sealed class ItemIdentityProvider : IItemIdentityProvider
{
    /// <summary>Nom de la clé dans le magasin.</summary>
    public const string KeyName = "identity";

    private readonly ReadOnlyMemory<byte>? _key;

    /// <summary>
    /// Initializes a new instance of the <see cref="ItemIdentityProvider"/> class.
    /// </summary>
    /// <param name="keyStore">Magasin de clés.</param>
    /// <param name="logger">Journal.</param>
    public ItemIdentityProvider(IPluginKeyStore keyStore, ILogger<ItemIdentityProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(keyStore);
        ArgumentNullException.ThrowIfNull(logger);
        var result = keyStore.GetOrCreateKey(KeyName, CorruptKeyPolicy.Fail);
        _key = result.Key;
        if (!result.IsAvailable)
        {
            logger.LogError(
                "Clé d'identité indisponible ({Status}) : canal et recherche Odysee désactivés jusqu'à l'intervention de l'administrateur.",
                result.Status);
        }
    }

    /// <inheritdoc />
    public bool IsAvailable => _key is not null;

    /// <inheritdoc />
    public string GetItemExternalId(string claimId)
    {
        if (_key is not { } key)
        {
            throw new InvalidOperationException("Clé d'identité Odysee indisponible.");
        }

        return ItemIdentity.ComputeItemExternalId(key.Span, claimId);
    }
}
