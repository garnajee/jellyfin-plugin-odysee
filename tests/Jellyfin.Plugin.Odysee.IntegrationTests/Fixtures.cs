using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

namespace Jellyfin.Plugin.Odysee.IntegrationTests;

/// <summary>
/// Accès aux réponses Odysee réelles anonymisées de <c>tests/fixtures/odysee/</c> (copiées dans <c>Fixtures/</c>).
/// </summary>
internal static class Fixtures
{
    public static string Path(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    public static string Read(string name) => File.ReadAllText(Path(name));

    /// <summary>Désérialise une réponse <c>claim_search</c> complète (enveloppe JSON-RPC).</summary>
    public static ClaimSearchResult ClaimSearch(string name)
    {
        var rpc = JsonSerializer.Deserialize<JsonRpcResponse<ClaimSearchResult>>(Read(name))
            ?? throw new InvalidDataException(name);
        return rpc.Result ?? throw new InvalidDataException(name + " : pas de résultat");
    }

    /// <summary>Premier claim d'une réponse <c>claim_search</c>.</summary>
    public static OdyseeClaim SingleClaim(string name) => ClaimSearch(name).Items.First();
}
