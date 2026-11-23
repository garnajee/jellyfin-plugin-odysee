using System;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>Nature d'un échec d'appel Odysee (ADR-001 §5).</summary>
public enum OdyseeApiErrorKind
{
    /// <summary>Non précisé (code du prototype).</summary>
    Unknown = 0,

    /// <summary>Erreur de transport (connexion, DNS, TLS).</summary>
    Transport,

    /// <summary>Délai dépassé.</summary>
    Timeout,

    /// <summary>Statut HTTP inattendu (voir <see cref="OdyseeApiException.StatusCode"/>).</summary>
    Http,

    /// <summary>Erreur JSON-RPC (voir <see cref="OdyseeApiException.RpcCode"/>).</summary>
    JsonRpc,

    /// <summary>Réponse illisible.</summary>
    Parse,

    /// <summary>Limite de débit (429).</summary>
    RateLimited,

    /// <summary>Disjoncteur ouvert : appel non tenté.</summary>
    CircuitOpen,

    /// <summary>Redirection signée refusée (schéma, port, hôte ou forme hors des règles d'ADR-003 §3c).</summary>
    UntrustedRedirect,
}

/// <summary>
/// Échec d'appel Odysee. Le message ne contient jamais d'URL complète, de jeton ni de corps de réponse brut
/// (ADR-001 §5) : les appelants le construisent à partir de libellés symboliques.
/// </summary>
public sealed class OdyseeApiException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="OdyseeApiException"/> class.</summary>
    public OdyseeApiException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OdyseeApiException"/> class.</summary>
    /// <param name="message">Message.</param>
    public OdyseeApiException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OdyseeApiException"/> class.</summary>
    /// <param name="message">Message.</param>
    /// <param name="innerException">Cause.</param>
    public OdyseeApiException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OdyseeApiException"/> class.</summary>
    /// <param name="kind">Nature.</param>
    /// <param name="message">Message sans donnée privée.</param>
    /// <param name="innerException">Cause éventuelle.</param>
    public OdyseeApiException(OdyseeApiErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    /// <summary>Gets la nature de l'échec.</summary>
    public OdyseeApiErrorKind Kind { get; init; }

    /// <summary>Gets le statut HTTP (si <see cref="OdyseeApiErrorKind.Http"/> ou <see cref="OdyseeApiErrorKind.RateLimited"/>).</summary>
    public int? StatusCode { get; init; }

    /// <summary>Gets le code JSON-RPC (si <see cref="OdyseeApiErrorKind.JsonRpc"/>).</summary>
    public int? RpcCode { get; init; }

    /// <summary>Gets a value indicating whether l'échec est transitoire (un réessai unique est alors permis, ADR-001 §5).</summary>
    public bool IsTransient { get; init; }

    /// <summary>Gets le délai demandé par Odysee avant un nouvel essai (429).</summary>
    public TimeSpan? RetryAfter { get; init; }
}
