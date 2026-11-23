using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.IntegrationTests;

/// <summary>Gestionnaire HTTP espion : enregistre chaque requête, ne touche jamais le réseau.</summary>
internal sealed class SpyHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

    public SpyHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) => _responder = responder;

    public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests)
        {
            Requests.Add((request.Method, request.RequestUri!, body));
        }

        return _responder(request, body);
    }
}

internal sealed class SpyHttpClientFactory : IHttpClientFactory
{
    private readonly HttpMessageHandler _handler;

    public SpyHttpClientFactory(HttpMessageHandler handler) => _handler = handler;

    public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
}

internal sealed class FixedTimeProvider : TimeProvider
{
    private readonly DateTimeOffset _now;

    public FixedTimeProvider(DateTimeOffset now) => _now = now;

    public override DateTimeOffset GetUtcNow() => _now;
}
