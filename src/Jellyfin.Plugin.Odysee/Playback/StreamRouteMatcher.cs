// PROTOTYPE phase 0
// Routes de streaming de Jellyfin v12.4 (Jellyfin.Api/Controllers) :
//  VideosController   : Videos/{itemId}/stream, Videos/{itemId}/stream.{container}           (GET, HEAD)
//  AudioController    : Audio/{itemId}/stream, Audio/{itemId}/stream.{container}             (GET, HEAD)
//  DynamicHlsController : Videos|Audio/{itemId}/master.m3u8, main.m3u8, Videos/{itemId}/live.m3u8,
//                         Videos|Audio/{itemId}/hls1/{playlistId}/{segmentId}.{container}
//  HlsSegmentController : Videos/{itemId}/hls/{playlistId}/..., Audio/{itemId}/hls/{segmentId}/stream.mp3|aac
//  UniversalAudioController : Audio/{itemId}/universal
//  MediaInfoController : Items/{itemId}/PlaybackInfo (GET, POST)
// Seul /stream?static=true sur une source Http est un relais d'octets sans ffmpeg (VideosController L456-459).
using System;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>Nature d'une route.</summary>
public enum StreamRouteKind
{
    /// <summary>Route non concernée.</summary>
    None,

    /// <summary>Items/{id}/PlaybackInfo.</summary>
    PlaybackInfo,

    /// <summary>Relais d'octets autorisé (stream avec static=true).</summary>
    StaticStream,

    /// <summary>Transcodage, remux ou HLS : interdit pour Odysee.</summary>
    Blocked,
}

/// <summary>Résultat de correspondance.</summary>
/// <param name="Kind">Nature.</param>
/// <param name="ItemId">Identifiant de l'élément.</param>
public readonly record struct StreamRouteMatch(StreamRouteKind Kind, Guid ItemId);

/// <summary>
/// Logique pure de correspondance des routes de streaming (testable sans serveur).
/// </summary>
public static class StreamRouteMatcher
{
    /// <summary>
    /// Classe une route.
    /// </summary>
    /// <param name="path">Chemin de la requête (avec ou sans BaseUrl).</param>
    /// <param name="staticQueryValue">Valeur du paramètre <c>static</c> (insensible à la casse côté appelant).</param>
    /// <returns>La correspondance.</returns>
    public static StreamRouteMatch Match(string? path, string? staticQueryValue)
    {
        if (string.IsNullOrEmpty(path))
        {
            return default;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < segments.Length; i++)
        {
            var root = segments[i];
            var isVideos = root.Equals("Videos", StringComparison.OrdinalIgnoreCase);
            var isAudio = root.Equals("Audio", StringComparison.OrdinalIgnoreCase);
            var isItems = root.Equals("Items", StringComparison.OrdinalIgnoreCase);
            if (!(isVideos || isAudio || isItems) || !Guid.TryParse(segments[i + 1], out var itemId))
            {
                continue;
            }

            if (i + 2 >= segments.Length)
            {
                return default;
            }

            var action = segments[i + 2];
            var remaining = segments.Length - (i + 2);

            if (isItems)
            {
                return remaining == 1 && action.Equals("PlaybackInfo", StringComparison.OrdinalIgnoreCase)
                    ? new(StreamRouteKind.PlaybackInfo, itemId)
                    : default;
            }

            if (remaining == 1 && (action.Equals("stream", StringComparison.OrdinalIgnoreCase)
                || action.StartsWith("stream.", StringComparison.OrdinalIgnoreCase)))
            {
                return IsTrue(staticQueryValue)
                    ? new(StreamRouteKind.StaticStream, itemId)
                    : new(StreamRouteKind.Blocked, itemId);
            }

            if (action.Equals("master.m3u8", StringComparison.OrdinalIgnoreCase)
                || action.Equals("main.m3u8", StringComparison.OrdinalIgnoreCase)
                || action.Equals("live.m3u8", StringComparison.OrdinalIgnoreCase)
                || action.Equals("hls", StringComparison.OrdinalIgnoreCase)
                || action.Equals("hls1", StringComparison.OrdinalIgnoreCase)
                || (isAudio && action.Equals("universal", StringComparison.OrdinalIgnoreCase)))
            {
                return new(StreamRouteKind.Blocked, itemId);
            }

            return default;
        }

        return default;
    }

    private static bool IsTrue(string? value) => bool.TryParse(value, out var b) && b;
}
