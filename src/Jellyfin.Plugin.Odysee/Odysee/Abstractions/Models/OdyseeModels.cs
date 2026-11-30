// JSON models of the Odysee responses. Source of the fields: docs/odysee/api-inventory.md §2.1, §2.2, §3
// (real responses of 2026-11-19 and lbry-sdk docstrings OdyseeTeam@7080e2d).
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

/// <summary>JSON-RPC envelope of the SDK proxy.</summary>
/// <typeparam name="T">Result type.</typeparam>
public sealed class JsonRpcResponse<T>
{
    /// <summary>Gets or sets the result.</summary>
    [JsonPropertyName("result")]
    public T? Result { get; set; }

    /// <summary>Gets or sets the optional error (still HTTP 200).</summary>
    [JsonPropertyName("error")]
    public JsonRpcError? Error { get; set; }
}

/// <summary>JSON-RPC error.</summary>
public sealed class JsonRpcError
{
    /// <summary>Gets or sets the code.</summary>
    [JsonPropertyName("code")]
    public int Code { get; set; }

    /// <summary>Gets or sets the message.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

/// <summary>Result of <c>claim_search</c>.</summary>
public sealed class ClaimSearchResult
{
    /// <summary>Gets or sets the claims.</summary>
    [JsonPropertyName("items")]
    public List<OdyseeClaim> Items { get; set; } = new();
}

/// <summary>An LBRY/Odysee claim.</summary>
public sealed class OdyseeClaim
{
    /// <summary>Gets or sets the identifier (40 hex).</summary>
    [JsonPropertyName("claim_id")]
    public string? ClaimId { get; set; }

    /// <summary>Gets or sets the claim name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Gets or sets the canonical lbry:// URL.</summary>
    [JsonPropertyName("canonical_url")]
    public string? CanonicalUrl { get; set; }

    /// <summary>Gets or sets the type (stream, channel, repost, collection).</summary>
    [JsonPropertyName("value_type")]
    public string? ValueType { get; set; }

    /// <summary>Gets or sets the block timestamp (Unix seconds).</summary>
    [JsonPropertyName("timestamp")]
    [JsonConverter(typeof(LenientInt64Converter))]
    public long? Timestamp { get; set; }

    /// <summary>Gets or sets the claim value.</summary>
    [JsonPropertyName("value")]
    public ClaimValue? Value { get; set; }

    /// <summary>Gets or sets the signing channel.</summary>
    [JsonPropertyName("signing_channel")]
    public SigningChannel? SigningChannel { get; set; }
}

/// <summary>Value of a stream-type claim.</summary>
public sealed class ClaimValue
{
    /// <summary>Gets or sets the title.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>Gets or sets the description (Markdown).</summary>
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>Gets or sets the thumbnail.</summary>
    [JsonPropertyName("thumbnail")]
    public ClaimThumbnail? Thumbnail { get; set; }

    /// <summary>
    /// Gets or sets the raw value of <c>release_time</c> (string containing a Unix timestamp, api-inventory §3).
    /// Kept as is to distinguish "absent" from "present but unreadable" (audit F1).
    /// </summary>
    [JsonPropertyName("release_time")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement ReleaseTimeRaw { get; set; }

    /// <summary>Gets the state of <c>release_time</c>.</summary>
    [JsonIgnore]
    public TimestampState ReleaseTimeState => UnixTimestamp.GetState(ReleaseTimeRaw);

    /// <summary>
    /// Gets or sets the publication date in Unix seconds (null if absent or unreadable).
    /// Writing replaces the raw value with the corresponding string (the form returned by Odysee).
    /// </summary>
    [JsonIgnore]
    public long? ReleaseTime
    {
        get
        {
            return UnixTimestamp.TryRead(ReleaseTimeRaw, out var seconds) ? seconds : null;
        }

        set
        {
            ReleaseTimeRaw = value is long seconds
                ? JsonSerializer.SerializeToElement(seconds.ToString(CultureInfo.InvariantCulture))
                : default;
        }
    }

    /// <summary>Gets or sets the video info.</summary>
    [JsonPropertyName("video")]
    public ClaimVideo? Video { get; set; }

    /// <summary>Gets or sets the tags.</summary>
    [JsonPropertyName("tags")]
    public List<string>? Tags { get; set; }

    /// <summary>Gets or sets the stream type (video, audio...).</summary>
    [JsonPropertyName("stream_type")]
    public string? StreamType { get; set; }

    /// <summary>Gets or sets the source.</summary>
    [JsonPropertyName("source")]
    public ClaimSource? Source { get; set; }

    /// <summary>Gets or sets the price (absent if free).</summary>
    [JsonPropertyName("fee")]
    public ClaimFee? Fee { get; set; }
}

/// <summary>Thumbnail.</summary>
public sealed class ClaimThumbnail
{
    /// <summary>Gets or sets the URL.</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

/// <summary>Video info.</summary>
public sealed class ClaimVideo
{
    /// <summary>Gets or sets the duration in seconds.</summary>
    [JsonPropertyName("duration")]
    [JsonConverter(typeof(LenientInt64Converter))]
    public long? Duration { get; set; }

    /// <summary>Gets or sets the width.</summary>
    [JsonPropertyName("width")]
    [JsonConverter(typeof(LenientInt32Converter))]
    public int? Width { get; set; }

    /// <summary>Gets or sets the height.</summary>
    [JsonPropertyName("height")]
    [JsonConverter(typeof(LenientInt32Converter))]
    public int? Height { get; set; }
}

/// <summary>Source of the file.</summary>
public sealed class ClaimSource
{
    /// <summary>Gets or sets the MIME type (e.g. video/mp4).</summary>
    [JsonPropertyName("media_type")]
    public string? MediaType { get; set; }

    /// <summary>Gets or sets the sd hash (96 hex; the first 6 are used in the URL).</summary>
    [JsonPropertyName("sd_hash")]
    public string? SdHash { get; set; }

    /// <summary>Gets or sets the size in bytes (string).</summary>
    [JsonPropertyName("size")]
    [JsonConverter(typeof(LenientInt64Converter))]
    public long? Size { get; set; }
}

/// <summary>Price of a claim.</summary>
public sealed class ClaimFee
{
    /// <summary>Gets or sets the amount (string or number depending on the responses; parsed by the guard).</summary>
    [JsonPropertyName("amount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Amount { get; set; }

    /// <summary>Gets or sets the currency (LBC, USD...).</summary>
    [JsonPropertyName("currency")]
    public string? Currency { get; set; }
}

/// <summary>Signing channel (subset).</summary>
public sealed class SigningChannel
{
    /// <summary>Gets or sets the identifier.</summary>
    [JsonPropertyName("claim_id")]
    public string? ClaimId { get; set; }

    /// <summary>Gets or sets the name (@channel).</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Gets or sets the value.</summary>
    [JsonPropertyName("value")]
    public SigningChannelValue? Value { get; set; }
}

/// <summary>Value of the channel.</summary>
public sealed class SigningChannelValue
{
    /// <summary>Gets or sets the title.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>Gets or sets the channel thumbnail (api-inventory §3 : <c>signing_channel.value.thumbnail.url</c>).</summary>
    [JsonPropertyName("thumbnail")]
    public ClaimThumbnail? Thumbnail { get; set; }
}

/// <summary>Lighthouse result: identifiers only.</summary>
public sealed class LighthouseHit
{
    /// <summary>Gets or sets the claim identifier.</summary>
    [JsonPropertyName("claimId")]
    public string? ClaimId { get; set; }

    /// <summary>Gets or sets the name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }
}
