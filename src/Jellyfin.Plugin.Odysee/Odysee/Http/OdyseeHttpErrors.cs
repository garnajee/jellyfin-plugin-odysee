using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;

namespace Jellyfin.Plugin.Odysee.Odysee.Http;

/// <summary>
/// Fabrique des erreurs typées (ADR-001 §5). Les messages sont construits à partir de libellés symboliques seulement :
/// jamais d'URL, de terme de recherche, de jeton ni de corps de réponse (le message JSON-RPC d'Odysee peut contenir
/// un nom d'hôte interne, api-inventory §2.2 : il est examiné, jamais recopié).
/// </summary>
internal static class OdyseeHttpErrors
{
    /// <summary>Attente par défaut après un 429 sans <c>Retry-After</c> (ADR-003 §8).</summary>
    internal static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(120);

    private static readonly TimeSpan _maxRetryAfter = TimeSpan.FromHours(1);

    internal static OdyseeApiException Transport(string operation, Exception inner)
        => new(OdyseeApiErrorKind.Transport, operation + ": transport error", inner) { IsTransient = true };

    internal static OdyseeApiException Timeout(string operation, Exception inner)
        => new(OdyseeApiErrorKind.Timeout, operation + ": timeout", inner);

    internal static OdyseeApiException Parse(string operation, Exception? inner = null)
        => new(OdyseeApiErrorKind.Parse, operation + ": unreadable response", inner);

    internal static OdyseeApiException InvalidRedirect(string operation)
        => new(OdyseeApiErrorKind.UntrustedRedirect, operation + ": untrusted redirect target");

    internal static OdyseeApiException CircuitOpen(string operation)
        => new(OdyseeApiErrorKind.CircuitOpen, operation + ": circuit open");

    internal static OdyseeApiException Status(string operation, int status)
        => new(OdyseeApiErrorKind.Http, operation + ": HTTP " + status.ToString(CultureInfo.InvariantCulture))
        {
            StatusCode = status,
            IsTransient = status is 502 or 503 or 504,
        };

    /// <summary>Erreur JSON-RPC : seul le code est conservé ; « EOF » (erreur transitoire observée) autorise un réessai.</summary>
    internal static OdyseeApiException JsonRpc(string operation, int code, string? rpcMessage)
        => new(OdyseeApiErrorKind.JsonRpc, operation + ": JSON-RPC " + code.ToString(CultureInfo.InvariantCulture))
        {
            RpcCode = code,
            IsTransient = rpcMessage is not null && rpcMessage.Contains("EOF", StringComparison.Ordinal),
        };

    internal static OdyseeApiException RateLimited(string operation, TimeSpan retryAfter)
        => new(OdyseeApiErrorKind.RateLimited, operation + ": rate limited")
        {
            StatusCode = (int)HttpStatusCode.TooManyRequests,
            RetryAfter = retryAfter,
        };

    /// <summary>Erreur correspondant à une réponse non réussie (429 compris).</summary>
    internal static OdyseeApiException FromResponse(string operation, HttpResponseMessage response, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retry = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } date ? date - now : DefaultRetryAfter);
            if (retry < TimeSpan.FromSeconds(1) || retry > _maxRetryAfter)
            {
                retry = retry > _maxRetryAfter ? _maxRetryAfter : DefaultRetryAfter;
            }

            return RateLimited(operation, retry);
        }

        return Status(operation, (int)response.StatusCode);
    }

    /// <summary>Convertit une exception de bas niveau. L'annulation de l'appelant ne doit jamais arriver ici.</summary>
    internal static OdyseeApiException FromException(string operation, Exception exception)
        => exception switch
        {
            OdyseeApiException typed => typed,
            HttpRequestException => Transport(operation, exception),
            JsonException => Parse(operation, exception),
            OperationCanceledException => Timeout(operation, exception),
            _ => throw new ArgumentException("Exception non convertible.", nameof(exception)),
        };

    /// <summary>Vrai pour les échecs qui comptent pour le disjoncteur (panne d'Odysee, pas une requête refusée).</summary>
    internal static bool CountsForCircuit(OdyseeApiException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Kind switch
        {
            OdyseeApiErrorKind.Transport or OdyseeApiErrorKind.Timeout or OdyseeApiErrorKind.Parse => true,
            OdyseeApiErrorKind.Http => exception.StatusCode is >= 500,
            OdyseeApiErrorKind.JsonRpc => exception.IsTransient,
            _ => false,
        };
    }

    /// <summary>Libellé symbolique pour les diagnostics (jeu <c>[A-Za-z0-9 ._:+-]</c>).</summary>
    internal static string KindLabel(OdyseeApiException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Kind switch
        {
            OdyseeApiErrorKind.Http or OdyseeApiErrorKind.RateLimited when exception.StatusCode is { } status
                => "Http " + status.ToString(CultureInfo.InvariantCulture),
            OdyseeApiErrorKind.JsonRpc when exception.RpcCode is { } code
                => "JsonRpc " + code.ToString(CultureInfo.InvariantCulture),
            _ => exception.Kind.ToString(),
        };
    }
}
