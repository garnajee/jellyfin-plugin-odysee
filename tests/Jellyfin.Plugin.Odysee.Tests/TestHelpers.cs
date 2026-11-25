// PROTOTYPE phase 0
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Security;

namespace Jellyfin.Plugin.Odysee.Tests;

/// <summary>Gestionnaire HTTP factice : aucune requête réseau.</summary>
internal sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

    public FakeHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        return _responder(request, body);
    }
}

internal sealed class FakeHttpClientFactory : IHttpClientFactory
{
    private readonly HttpMessageHandler _handler;

    public FakeHttpClientFactory(HttpMessageHandler handler)
    {
        _handler = handler;
    }

    public List<string> CreatedNames { get; } = new();

    public HttpClient CreateClient(string name)
    {
        CreatedNames.Add(name);
        return new HttpClient(_handler, disposeHandler: false);
    }
}

internal sealed class FixedTimeProvider : TimeProvider
{
    public FixedTimeProvider(DateTimeOffset now)
    {
        Now = now;
    }

    public DateTimeOffset Now { get; set; }

    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class FakeSettings : IOdyseeSettings
{
    public bool ShowRestrictedAsUnavailable { get; set; } = true;

    public bool Enabled { get; set; } = true;

    public TimeSpan ThumbnailTtl { get; set; } = TimeSpan.FromMinutes(15);

    public bool RefuseUnverifiedCodec { get; set; }

    public bool OdyseeSearchEnabled { get; set; } = true;

    public string SearchPrefix { get; set; } = "ody:";

    public string Language { get; set; } = "en";
}

/// <summary>Magasin de clés en mémoire, à clés déterministes (octets 0..31 décalés par le nom).</summary>
internal sealed class FakeKeyStore : IPluginKeyStore
{
    private readonly Dictionary<Guid, int> _generations = new();
    private byte[]? _replaced;

    public KeyLoadStatus NextStatus { get; set; } = KeyLoadStatus.Loaded;

    /// <summary>Gets or sets a value indicating whether le fichier de clé « existe » (<see cref="KeyFileExists"/>).</summary>
    public bool FileExists { get; set; } = true;

    public int CreateCalls { get; private set; }

    public List<string> Requested { get; } = new();

    public static byte[] KeyFor(string name)
    {
        var key = new byte[32];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(i + name.Length);
        }

        return key;
    }

    public KeyLoadResult GetOrCreateKey(string name, CorruptKeyPolicy corruptPolicy)
    {
        Requested.Add(name);
        CreateCalls++;
        var available = NextStatus is KeyLoadStatus.Loaded or KeyLoadStatus.Created or KeyLoadStatus.Regenerated;
        return TestKeys.Result(NextStatus, available ? _replaced ?? KeyFor(name) : null);
    }

    public int ReplaceCalls { get; private set; }

    public KeyLoadResult ReplaceKey(string name)
    {
        ReplaceCalls++;
        FileExists = true;
        NextStatus = KeyLoadStatus.Loaded;
        var key = KeyFor(name);
        key[0] ^= 0x5A; // clé neuve, différente de l'ancienne
        _replaced = key;
        return TestKeys.Result(KeyLoadStatus.Created, key);
    }

    public bool KeyFileExists(string name) => FileExists;

    public int GetUserGeneration(Guid userId) => _generations.GetValueOrDefault(userId);

    public int AdvanceUserGeneration(Guid userId) => _generations[userId] = GetUserGeneration(userId) + 1;
}

internal static class TestKeys
{
    /// <summary>Clé de test : octets 0..31.</summary>
    public static byte[] Sequential()
    {
        var key = new byte[32];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = (byte)i;
        }

        return key;
    }

    public static KeyLoadResult Result(KeyLoadStatus status, byte[]? key)
        => (KeyLoadResult)Activator.CreateInstance(
            typeof(KeyLoadResult),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null,
            new object?[] { status, key },
            null)!;
}

internal static class Claims
{
    public const string FreeId = "ee58d95e7e42ec9479e13b28d57556f9ffb373dc";
    public const string SdHash = "786fca1234567890abcdef1234567890abcdef1234567890abcdef1234567890abcdef1234567890abcdef1234567890";

    public static readonly DateTimeOffset Now = new(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Claim gratuit et lisible, d'après la réponse réelle décrite dans api-inventory §3.</summary>
    public static OdyseeClaim Free(string? id = null) => new()
    {
        ClaimId = id ?? FreeId,
        Name = "channel-roundup-may-2026",
        ValueType = "stream",
        Timestamp = 1779000000,
        Value = new ClaimValue
        {
            Title = "Channel Roundup: May 2026",
            Description = "Description",
            Thumbnail = new ClaimThumbnail { Url = "https://thumbs.odycdn.com/x.webp" },
            ReleaseTime = 1778900000,
            Video = new ClaimVideo { Duration = 600, Width = 1920, Height = 1080 },
            Tags = new List<string> { "odysee", "c:disable-comments" },
            StreamType = "video",
            Source = new ClaimSource { MediaType = "video/mp4", SdHash = SdHash, Size = 361921226 },
        },
        SigningChannel = new SigningChannel { ClaimId = "8", Name = "@Odysee", Value = new SigningChannelValue { Title = "Odysee" } },
    };

    public static ClaimFee Fee(string json) => new() { Amount = JsonDocument.Parse(json).RootElement.Clone(), Currency = "LBC" };

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    public static string ClaimSearchJson(params OdyseeClaim[] claims)
        => JsonSerializer.Serialize(new { jsonrpc = "2.0", result = new { items = claims, page = 1, page_size = claims.Length }, id = 1 });
}

/// <summary>Identité en mémoire, clé de test fixe (octets 0..31).</summary>
internal sealed class FakeIdentity : Jellyfin.Plugin.Odysee.Catalog.IItemIdentityProvider
{
    public bool IsAvailable { get; set; } = true;

    public Guid GetFolderId(string folderName)
        => IsAvailable
            ? Jellyfin.Plugin.Odysee.Domain.ItemIdentity.ComputeFolderGuid(TestKeys.Sequential(), folderName)
            : throw new InvalidOperationException("Clé d'identité indisponible.");

    public string GetItemExternalId(string claimId)
        => IsAvailable
            ? Jellyfin.Plugin.Odysee.Domain.ItemIdentity.ComputeItemExternalId(TestKeys.Sequential(), claimId)
            : throw new InvalidOperationException("Clé d'identité indisponible.");

    public string GetSlotItemExternalId(string scope, string claimId)
        => IsAvailable
            ? Jellyfin.Plugin.Odysee.Domain.ItemIdentity.ComputeSlotItemExternalId(TestKeys.Sequential(), scope, claimId)
            : throw new InvalidOperationException("Clé d'identité indisponible.");

    public string GetSlotFolderExternalId(string scope, string folderKey)
        => IsAvailable
            ? Jellyfin.Plugin.Odysee.Domain.ItemIdentity.ComputeSlotFolderExternalId(TestKeys.Sequential(), scope, folderKey)
            : throw new InvalidOperationException("Clé d'identité indisponible.");
}

/// <summary>Emplacements de canaux privés sur un dossier temporaire, clé déterministe.</summary>
internal sealed class TestSlots : IDisposable
{
    public TestSlots(int capacity = 12)
    {
        Directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "odysee-slots-" + Guid.NewGuid().ToString("N"));
        Keys = new FakeKeyStore { FileExists = false }; // première installation : la clé est créée…
        Capacity = capacity;
        Store = Open();
        _ = Store.IsAvailable;
        Keys.FileExists = true; // … et existe ensuite (redémarrages)
        Library = System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, LibraryProxy>();
        ChannelDirectory = new Jellyfin.Plugin.Odysee.Catalog.PrivateChannelDirectory(Store, Library);
    }

    public string Directory { get; }

    public FakeKeyStore Keys { get; }

    public int Capacity { get; set; }

    public Jellyfin.Plugin.Odysee.Catalog.UserSlotStore Store { get; }

    public MediaBrowser.Controller.Library.ILibraryManager Library { get; }

    public Jellyfin.Plugin.Odysee.Catalog.PrivateChannelDirectory ChannelDirectory { get; }

    /// <summary>Gets the users for whom the plugin is disabled (v0.3.0).</summary>
    public HashSet<Guid> Disabled { get; } = new();

    /// <summary>Ouvre un nouveau magasin sur le même dossier (redémarrage).</summary>
    public Jellyfin.Plugin.Odysee.Catalog.UserSlotStore Open() => new(Keys, Directory, () => Capacity, Microsoft.Extensions.Logging.Abstractions.NullLogger<Jellyfin.Plugin.Odysee.Catalog.UserSlotStore>.Instance, Disabled.Contains);

    /// <summary>Directory over a given library manager.</summary>
    public Jellyfin.Plugin.Odysee.Catalog.PrivateChannelDirectory DirectoryOver(MediaBrowser.Controller.Library.ILibraryManager library) => new(Store, library);

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, true);
        }
        catch (System.IO.IOException)
        {
        }
    }
}

/// <summary>Configuration en mémoire.</summary>
internal sealed class FakeConfigurationAccessor : IPluginConfigurationAccessor
{
    public PluginConfiguration Current { get; } = new();

    public int Writes { get; private set; }

    public void SetIdentityCheckValue(string value)
    {
        Writes++;
        Current.IdentityCheckValue = value;
    }

    public void SetUserChannelMigrationVersion(int version)
    {
        Writes++;
        Current.UserChannelMigrationVersion = version;
    }

    public void SetItemRatingVersion(int version)
    {
        Writes++;
        Current.ItemRatingVersion = version;
    }

    public void SetItemTextLanguage(string language)
    {
        Writes++;
        Current.ItemTextLanguage = language;
    }

    public void SetDisabledUserIds(IReadOnlyCollection<Guid> userIds)
    {
        Writes++;
        Current.DisabledUserIds = System.Linq.Enumerable.ToArray(userIds);
    }

    public void AcceptIdentityReset(string value)
    {
        Writes++;
        Current.IdentityCheckValue = value;
        Current.IdentityResetAcceptedValue = value;
    }
}

/// <summary>Recensement en mémoire.</summary>
internal sealed class FakeCensus : Jellyfin.Plugin.Odysee.Catalog.IOdyseeItemCensus
{
    public List<Jellyfin.Plugin.Odysee.Catalog.StoredOdyseeItem> Items { get; } = new();

    public bool Throw { get; set; }

    public int Calls { get; private set; }

    public IReadOnlyList<Jellyfin.Plugin.Odysee.Catalog.StoredOdyseeItem> GetStoredItems(int limit)
    {
        Calls++;
        return Throw ? throw new InvalidOperationException("base pas prête") : Items;
    }
}

/// <summary>Faux <c>ILibraryManager</c> : seul <c>GetNewItemId</c> est calculé (formule de l'hôte), le reste renvoie la valeur par défaut.</summary>
#pragma warning disable CA1852 // DispatchProxy génère un sous-type : la classe ne peut pas être scellée.
internal class LibraryProxy : System.Reflection.DispatchProxy
{
    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "GetNewItemId" && args is { Length: 2 } && args[0] is string key && args[1] is Type type)
        {
            return Jellyfin.Plugin.Odysee.Domain.ItemIdentity.ComputeNewItemId(key, type.FullName!);
        }

        var returnType = targetMethod?.ReturnType;
        return returnType is { IsValueType: true } && returnType != typeof(void) ? Activator.CreateInstance(returnType) : null;
    }
}
#pragma warning restore CA1852

/// <summary>Canal privé de test : emplacement 0 affecté à <see cref="Owner"/>, sur une bibliothèque factice donnée.</summary>
internal sealed class PrivateFixture
{
    public static readonly Guid Owner = new("aaaaaaaa-0000-4000-8000-000000000001");

    public static readonly Guid Other = new("bbbbbbbb-0000-4000-8000-000000000002");

    public PrivateFixture(MediaBrowser.Controller.Library.ILibraryManager library)
    {
        Slots = new TestSlots();
        Slots.Store.GetOrAssign(Owner);
        Directory = Slots.DirectoryOver(library);
        Lookup = new Jellyfin.Plugin.Odysee.Catalog.OdyseeItemLookup(library, Directory);
    }

    public TestSlots Slots { get; }

    public Jellyfin.Plugin.Odysee.Catalog.PrivateChannelDirectory Directory { get; }

    public Jellyfin.Plugin.Odysee.Catalog.OdyseeItemLookup Lookup { get; }

    /// <summary>Gets l'Id du canal de l'emplacement 0 (formule de l'hôte, indépendante de la bibliothèque factice).</summary>
    public Guid ChannelId => Jellyfin.Plugin.Odysee.Domain.ItemIdentity.ComputeChannelId(Slots.Store.ProviderName(0));

    public string Scope => Slots.Store.Scope(0)!;

    /// <summary>Id externe authentique d'un claim dans le canal de test.</summary>
    public string ExternalId(string claimId) => Jellyfin.Plugin.Odysee.Domain.ItemIdentity.ComputeSlotItemExternalId(TestKeys.Sequential(), Scope, claimId);
}
