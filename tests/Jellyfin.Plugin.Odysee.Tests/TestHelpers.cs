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
    private readonly byte[] _key = new byte[32];

    public FakeSettings()
    {
        for (var i = 0; i < _key.Length; i++)
        {
            _key[i] = (byte)i;
        }
    }

    public string? AssumedVideoCodec { get; set; }

    public string? AssumedAudioCodec { get; set; }

    public ReadOnlySpan<byte> TokenKey => _key;

    public TimeSpan PlayTokenLifetime { get; set; } = TimeSpan.FromHours(8);

    public int MediaSourceRevision { get; set; }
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
