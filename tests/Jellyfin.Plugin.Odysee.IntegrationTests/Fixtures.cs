using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

namespace Jellyfin.Plugin.Odysee.IntegrationTests;

/// <summary>
/// Access to the real anonymized Odysee responses of <c>tests/fixtures/odysee/</c> (copied into <c>Fixtures/</c>).
/// </summary>
internal static class Fixtures
{
    public static string Path(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    public static string Read(string name) => File.ReadAllText(Path(name));

    /// <summary>Deserializes a complete <c>claim_search</c> response (JSON-RPC envelope).</summary>
    public static ClaimSearchResult ClaimSearch(string name)
    {
        var rpc = JsonSerializer.Deserialize<JsonRpcResponse<ClaimSearchResult>>(Read(name))
            ?? throw new InvalidDataException(name);
        return rpc.Result ?? throw new InvalidDataException(name + " : no result");
    }

    /// <summary>First claim of a <c>claim_search</c> response.</summary>
    public static OdyseeClaim SingleClaim(string name) => ClaimSearch(name).Items.First();
}
