// Modèles JSON des réponses Odysee. Source des champs : docs/odysee/api-inventory.md §2.1, §2.2, §3
// (réponses réelles du 2026-11-19 et docstrings lbry-sdk OdyseeTeam@7080e2d).
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

/// <summary>Enveloppe JSON-RPC du proxy SDK.</summary>
/// <typeparam name="T">Type du résultat.</typeparam>
public sealed class JsonRpcResponse<T>
{
    /// <summary>Gets or sets le résultat.</summary>
    [JsonPropertyName("result")]
    public T? Result { get; set; }

    /// <summary>Gets or sets l'erreur éventuelle (HTTP 200 quand même).</summary>
    [JsonPropertyName("error")]
    public JsonRpcError? Error { get; set; }
}

/// <summary>Erreur JSON-RPC.</summary>
public sealed class JsonRpcError
{
    /// <summary>Gets or sets le code.</summary>
    [JsonPropertyName("code")]
    public int Code { get; set; }

    /// <summary>Gets or sets le message.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

/// <summary>Résultat de <c>claim_search</c>.</summary>
public sealed class ClaimSearchResult
{
    /// <summary>Gets or sets les claims.</summary>
    [JsonPropertyName("items")]
    public List<OdyseeClaim> Items { get; set; } = new();
}

/// <summary>Un claim LBRY/Odysee.</summary>
public sealed class OdyseeClaim
{
    /// <summary>Gets or sets l'identifiant (40 hex).</summary>
    [JsonPropertyName("claim_id")]
    public string? ClaimId { get; set; }

    /// <summary>Gets or sets le nom du claim.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Gets or sets l'URL canonique lbry://.</summary>
    [JsonPropertyName("canonical_url")]
    public string? CanonicalUrl { get; set; }

    /// <summary>Gets or sets le type (stream, channel, repost, collection).</summary>
    [JsonPropertyName("value_type")]
    public string? ValueType { get; set; }

    /// <summary>Gets or sets l'horodatage du bloc (secondes Unix).</summary>
    [JsonPropertyName("timestamp")]
    [JsonConverter(typeof(LenientInt64Converter))]
    public long? Timestamp { get; set; }

    /// <summary>Gets or sets la valeur du claim.</summary>
    [JsonPropertyName("value")]
    public ClaimValue? Value { get; set; }

    /// <summary>Gets or sets la chaîne signataire.</summary>
    [JsonPropertyName("signing_channel")]
    public SigningChannel? SigningChannel { get; set; }
}

/// <summary>Valeur d'un claim de type stream.</summary>
public sealed class ClaimValue
{
    /// <summary>Gets or sets le titre.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>Gets or sets la description (Markdown).</summary>
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>Gets or sets la miniature.</summary>
    [JsonPropertyName("thumbnail")]
    public ClaimThumbnail? Thumbnail { get; set; }

    /// <summary>
    /// Gets or sets la valeur brute de <c>release_time</c> (chaîne contenant un timestamp Unix, api-inventory §3).
    /// Conservée telle quelle pour distinguer « absente » de « présente mais illisible » (audit F1).
    /// </summary>
    [JsonPropertyName("release_time")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement ReleaseTimeRaw { get; set; }

    /// <summary>Gets l'état de <c>release_time</c>.</summary>
    [JsonIgnore]
    public TimestampState ReleaseTimeState => UnixTimestamp.GetState(ReleaseTimeRaw);

    /// <summary>
    /// Gets or sets la date de publication en secondes Unix (null si absente ou illisible).
    /// L'écriture remplace la valeur brute par la chaîne correspondante (forme renvoyée par Odysee).
    /// </summary>
    [JsonIgnore]
    public long? ReleaseTime
    {
        get => UnixTimestamp.TryRead(ReleaseTimeRaw, out var seconds) ? seconds : null;
        set => ReleaseTimeRaw = value is long seconds
            ? JsonSerializer.SerializeToElement(seconds.ToString(CultureInfo.InvariantCulture))
            : default;
    }

    /// <summary>Gets or sets les infos vidéo.</summary>
    [JsonPropertyName("video")]
    public ClaimVideo? Video { get; set; }

    /// <summary>Gets or sets les tags.</summary>
    [JsonPropertyName("tags")]
    public List<string>? Tags { get; set; }

    /// <summary>Gets or sets le type de flux (video, audio…).</summary>
    [JsonPropertyName("stream_type")]
    public string? StreamType { get; set; }

    /// <summary>Gets or sets la source.</summary>
    [JsonPropertyName("source")]
    public ClaimSource? Source { get; set; }

    /// <summary>Gets or sets le prix (absent si gratuit).</summary>
    [JsonPropertyName("fee")]
    public ClaimFee? Fee { get; set; }
}

/// <summary>Miniature.</summary>
public sealed class ClaimThumbnail
{
    /// <summary>Gets or sets l'URL.</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

/// <summary>Infos vidéo.</summary>
public sealed class ClaimVideo
{
    /// <summary>Gets or sets la durée en secondes.</summary>
    [JsonPropertyName("duration")]
    [JsonConverter(typeof(LenientInt64Converter))]
    public long? Duration { get; set; }

    /// <summary>Gets or sets la largeur.</summary>
    [JsonPropertyName("width")]
    [JsonConverter(typeof(LenientInt32Converter))]
    public int? Width { get; set; }

    /// <summary>Gets or sets la hauteur.</summary>
    [JsonPropertyName("height")]
    [JsonConverter(typeof(LenientInt32Converter))]
    public int? Height { get; set; }
}

/// <summary>Source du fichier.</summary>
public sealed class ClaimSource
{
    /// <summary>Gets or sets le type MIME (ex. video/mp4).</summary>
    [JsonPropertyName("media_type")]
    public string? MediaType { get; set; }

    /// <summary>Gets or sets le hash sd (96 hex ; les 6 premiers servent dans l'URL).</summary>
    [JsonPropertyName("sd_hash")]
    public string? SdHash { get; set; }

    /// <summary>Gets or sets la taille en octets (chaîne).</summary>
    [JsonPropertyName("size")]
    [JsonConverter(typeof(LenientInt64Converter))]
    public long? Size { get; set; }
}

/// <summary>Prix d'un claim.</summary>
public sealed class ClaimFee
{
    /// <summary>Gets or sets le montant (chaîne ou nombre selon les réponses ; analysé par la garde).</summary>
    [JsonPropertyName("amount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Amount { get; set; }

    /// <summary>Gets or sets la devise (LBC, USD…).</summary>
    [JsonPropertyName("currency")]
    public string? Currency { get; set; }
}

/// <summary>Chaîne signataire (sous-ensemble).</summary>
public sealed class SigningChannel
{
    /// <summary>Gets or sets l'identifiant.</summary>
    [JsonPropertyName("claim_id")]
    public string? ClaimId { get; set; }

    /// <summary>Gets or sets le nom (@chaine).</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Gets or sets la valeur.</summary>
    [JsonPropertyName("value")]
    public SigningChannelValue? Value { get; set; }
}

/// <summary>Valeur de la chaîne.</summary>
public sealed class SigningChannelValue
{
    /// <summary>Gets or sets le titre.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>Gets or sets la miniature de la chaîne (api-inventory §3 : <c>signing_channel.value.thumbnail.url</c>).</summary>
    [JsonPropertyName("thumbnail")]
    public ClaimThumbnail? Thumbnail { get; set; }
}

/// <summary>Résultat lighthouse : uniquement des identifiants.</summary>
public sealed class LighthouseHit
{
    /// <summary>Gets or sets l'identifiant du claim.</summary>
    [JsonPropertyName("claimId")]
    public string? ClaimId { get; set; }

    /// <summary>Gets or sets le nom.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }
}
