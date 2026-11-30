using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>Actual codecs of an MP4, read from the <c>moov</c> atom (names in the ffprobe format used by Jellyfin).</summary>
/// <param name="VideoCodec">Video codec (<c>h264</c>, <c>hevc</c>, <c>vp9</c>, <c>av1</c>).</param>
/// <param name="VideoProfile">Video profile (e.g. <c>High</c>, <c>Main 10</c>).</param>
/// <param name="VideoLevel">Level (raw value, e.g. 41 for H.264 4.1, 120 for HEVC 4.0).</param>
/// <param name="Width">Width.</param>
/// <param name="Height">Height.</param>
/// <param name="BitDepth">Bit depth.</param>
/// <param name="AudioCodec">Audio codec (<c>aac</c>, <c>mp3</c>, <c>opus</c>, <c>flac</c>, <c>ac3</c>, <c>eac3</c>), null if no audio track.</param>
/// <param name="AudioProfile">AAC profile (<c>LC</c>, <c>HE-AAC</c>...).</param>
/// <param name="Channels">Number of channels.</param>
/// <param name="SampleRate">Sample rate.</param>
/// <param name="AudioAssumed">True if the audio track could not be read (moov truncated at the cap): AAC assumed.</param>
public sealed record CodecInfo(
    string VideoCodec,
    string? VideoProfile,
    double? VideoLevel,
    int? Width,
    int? Height,
    int? BitDepth,
    string? AudioCodec,
    string? AudioProfile,
    int? Channels,
    int? SampleRate,
    bool AudioAssumed = false);

/// <summary>Response to a bounded Range read.</summary>
/// <param name="StatusCode">HTTP status.</param>
/// <param name="RangeStart">Start announced by <c>Content-Range</c>.</param>
/// <param name="TotalLength">Total size announced by <c>Content-Range</c>.</param>
/// <param name="Data">Bytes read (never more than requested).</param>
public sealed record RangeReadResult(int StatusCode, long? RangeStart, long? TotalLength, byte[] Data);

/// <summary>Reads <paramref name="length"/> bytes from <paramref name="offset"/> (one Range request).</summary>
/// <param name="offset">Offset.</param>
/// <param name="length">Maximum length.</param>
/// <param name="cancellationToken">Cancellation.</param>
/// <returns>The response.</returns>
public delegate Task<RangeReadResult> RangeReader(long offset, int length, CancellationToken cancellationToken);

/// <summary>Outcome of a probe.</summary>
public enum ProbeOutcome
{
    /// <summary>Codecs read.</summary>
    Ok,

    /// <summary>A read did not receive a consistent direct 206 (RS-M9): the signed URL must not be cached.</summary>
    NotPartialContent,

    /// <summary>Cap of 3 requests or 4 MiB reached.</summary>
    TooLarge,

    /// <summary>Unsupported box, codec or structure.</summary>
    Unsupported,

    /// <summary>Inconsistent MP4 structure.</summary>
    Malformed,
}

/// <summary>Result of a probe.</summary>
/// <param name="Outcome">Outcome.</param>
/// <param name="Codecs">Codecs (if <see cref="ProbeOutcome.Ok"/>).</param>
/// <param name="Requests">Requests issued.</param>
/// <param name="BytesRead">Bytes read.</param>
public sealed record ProbeResult(ProbeOutcome Outcome, CodecInfo? Codecs, int Requests, long BytesRead);

/// <summary>
/// Bounded MP4 probe (ADR-003 §5): at most 3 Range requests and 4 MiB read in total; <c>moov</c> at the front (faststart) or
/// after <c>mdat</c>. Parser written in the plugin: neither ffprobe nor ffmpeg. Any response other than a 206 whose
/// <c>Content-Range</c> starts at the requested byte makes the probe fail.
/// </summary>
public static class Mp4CodecProbe
{
    /// <summary>Maximum number of requests.</summary>
    public const int MaxRequests = 3;

    /// <summary>Bytes read at most, all requests combined (4 MiB).</summary>
    public const int MaxBytes = 4 * 1024 * 1024;

    /// <summary>Size of a header read (64 KiB).</summary>
    public const int HeaderRead = 64 * 1024;

    private const int MaxTopLevelBoxes = 64;

    /// <summary>
    /// Probes an MP4.
    /// </summary>
    /// <param name="reader">Range reader.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The result.</returns>
    public static async Task<ProbeResult> ProbeAsync(RangeReader reader, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var state = new ProbeState(reader);
        try
        {
            if (!await state.LoadAsync(0, HeaderRead, cancellationToken).ConfigureAwait(false))
            {
                return state.Result(state.BadStatus ? ProbeOutcome.NotPartialContent : ProbeOutcome.Malformed);
            }

            long pos = 0;
            for (var i = 0; i < MaxTopLevelBoxes; i++)
            {
                var total = state.Total;
                if (pos + 8 > total)
                {
                    return state.Result(ProbeOutcome.Unsupported); // no moov
                }

                var headerLength = (int)Math.Min(16, total - pos);
                var header = state.Slice(pos, headerLength);
                if (header is null)
                {
                    if (!await state.LoadAsync(pos, HeaderRead, cancellationToken).ConfigureAwait(false))
                    {
                        return state.Result(state.BadStatus ? ProbeOutcome.NotPartialContent : ProbeOutcome.TooLarge);
                    }

                    header = state.Slice(pos, headerLength);
                    if (header is null)
                    {
                        return state.Result(ProbeOutcome.Malformed);
                    }
                }

                var (size, type, _) = ReadBoxHeader(header, 0, total - pos);
                if (type == "moov")
                {
                    // A moov can exceed 4 MiB (video of several hours): we read what the cap allows and the incremental analysis
                    // stops at the stsd reached (ADR-003 §5).
                    var covered = state.CoveredEnd(pos);
                    if (covered < pos + size && covered - pos >= 16
                        && TryParsePrefix(state.Slice(pos, (int)(covered - pos))!, size) is { AudioAssumed: false } early)
                    {
                        return state.Result(ProbeOutcome.Ok, early); // both stsd are already read: no further read
                    }

                    if (covered < pos + size
                        && !await state.LoadAsync(covered, (int)Math.Min(pos + size - covered, MaxBytes), cancellationToken).ConfigureAwait(false)
                        && state.BadStatus)
                    {
                        return state.Result(ProbeOutcome.NotPartialContent);
                    }

                    var available = Math.Min(state.CoveredEnd(pos), pos + size) - pos;
                    var moov = available >= 16 ? state.Slice(pos, (int)available) : null;
                    if (moov is null)
                    {
                        return state.Result(ProbeOutcome.TooLarge);
                    }

                    var codecs = ParseMoov(moov, size);
                    return codecs is not null
                        ? state.Result(ProbeOutcome.Ok, codecs)
                        : state.Result(available < size ? ProbeOutcome.TooLarge : ProbeOutcome.Unsupported);
                }

                pos += size;
            }

            return state.Result(ProbeOutcome.Unsupported);
        }
        catch (NotSupportedException)
        {
            return state.Result(ProbeOutcome.Unsupported);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException or OverflowException or InvalidOperationException)
        {
            return state.Result(ProbeOutcome.Malformed);
        }
    }

    /// <summary>
    /// Parses a <c>moov</c> atom, possibly truncated at the read cap.
    /// </summary>
    /// <param name="moov">First bytes of the <c>moov</c> box, header included.</param>
    /// <param name="declaredSize">Announced size of the box.</param>
    /// <returns>The codecs, or null if no video track was read.</returns>
    internal static CodecInfo? ParseMoov(byte[] moov, long declaredSize)
    {
        var truncated = moov.Length < declaredSize;
        var (_, type, headerLength) = ReadBoxHeader(moov, 0, declaredSize);
        if (type != "moov")
        {
            throw new FormatException("moov");
        }

        VideoTrack? video = null;
        AudioTrack? audio = null;
        foreach (var trak in Prefix(moov, headerLength, moov.Length).Where(b => b.Type == "trak"))
        {
            try
            {
                var mdia = FindPrefix(moov, trak, "mdia");
                var hdlr = mdia is null ? null : FindPrefix(moov, mdia.Value, "hdlr");
                var minf = mdia is null ? null : FindPrefix(moov, mdia.Value, "minf");
                var stbl = minf is null ? null : FindPrefix(moov, minf.Value, "stbl");
                var stsd = stbl is null ? null : FindPrefix(moov, stbl.Value, "stsd");
                if (hdlr is null || stsd is null)
                {
                    continue;
                }

                // hdlr: version/flags (4), pre_defined (4), handler_type (4).
                Require(moov, hdlr.Value.PayloadStart, 12);
                var handler = Encoding.ASCII.GetString(moov, hdlr.Value.PayloadStart + 8, 4);
                if (handler == "vide" && video is null)
                {
                    video = ParseVideoEntry(moov, FirstEntry(moov, stsd.Value)) ?? throw new NotSupportedException();
                }
                else if (handler == "soun" && audio is null)
                {
                    audio = ParseAudioEntry(moov, FirstEntry(moov, stsd.Value)) ?? throw new NotSupportedException();
                }
            }
            catch (FormatException) when (truncated)
            {
                break; // tracks beyond the bytes read
            }
        }

        if (video is null)
        {
            return null;
        }

        // Truncated moov with no audio track read: audio unknown, assumed AAC (ADR-003 §5 fallback), flagged.
        var audioAssumed = audio is null && truncated;
        return new CodecInfo(
            video.Codec,
            video.Profile,
            video.Level,
            video.Width,
            video.Height,
            video.BitDepth,
            audio?.Codec ?? (audioAssumed ? "aac" : null),
            audio?.Profile,
            audio?.Channels,
            audio?.SampleRate,
            audioAssumed);
    }

    private static CodecInfo? TryParsePrefix(byte[] prefix, long declaredSize)
    {
        try
        {
            return ParseMoov(prefix, declaredSize);
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return null; // the full analysis, after reading, will decide
        }
    }

    private static Box FirstEntry(byte[] buffer, Box stsd)
    {
        // stsd: version/flags (4), entry_count (4), then the sample entries (boxes).
        Require(buffer, stsd.PayloadStart, 8);
        var count = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(stsd.PayloadStart + 4, 4));
        if (count == 0)
        {
            throw new FormatException("empty stsd");
        }

        return Children(buffer, stsd.PayloadStart + 8, stsd.End).First();
    }

    private static VideoTrack? ParseVideoEntry(byte[] b, Box entry)
    {
        // VisualSampleEntry: 78 bytes after the header; width and height at +24 and +26 of the payload.
        Require(b, entry.PayloadStart, 78);
        var width = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(entry.PayloadStart + 24, 2));
        var height = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(entry.PayloadStart + 26, 2));
        var children = Children(b, entry.PayloadStart + 78, entry.End).ToList();
        int? w = width > 0 ? width : null;
        int? h = height > 0 ? height : null;
        switch (entry.Type)
        {
            case "avc1":
            case "avc3":
                {
                    var avcC = children.FirstOrDefault(c => c.Type == "avcC");
                    if (avcC.Type is null)
                    {
                        return new VideoTrack("h264", null, null, w, h, 8);
                    }

                    Require(b, avcC.PayloadStart, 4);
                    var profile = b[avcC.PayloadStart + 1];
                    var compat = b[avcC.PayloadStart + 2];
                    var level = b[avcC.PayloadStart + 3];
                    return new VideoTrack("h264", H264Profile(profile, compat), level, w, h, profile is 110 or 122 or 244 ? 10 : 8);
                }

            case "hvc1":
            case "hev1":
                {
                    var hvcC = children.FirstOrDefault(c => c.Type == "hvcC");
                    if (hvcC.Type is null)
                    {
                        return new VideoTrack("hevc", null, null, w, h, null);
                    }

                    Require(b, hvcC.PayloadStart, 19);
                    var profileIdc = b[hvcC.PayloadStart + 1] & 0x1F;
                    var level = b[hvcC.PayloadStart + 12];
                    var depth = (b[hvcC.PayloadStart + 17] & 0x07) + 8;
                    return new VideoTrack("hevc", HevcProfile(profileIdc), level, w, h, depth);
                }

            case "vp09":
                {
                    var vpcC = children.FirstOrDefault(c => c.Type == "vpcC");
                    if (vpcC.Type is null)
                    {
                        return new VideoTrack("vp9", null, null, w, h, null);
                    }

                    Require(b, vpcC.PayloadStart, 7);
                    var profile = b[vpcC.PayloadStart + 4];
                    var level = b[vpcC.PayloadStart + 5];
                    var depth = b[vpcC.PayloadStart + 6] >> 4;
                    return new VideoTrack("vp9", "Profile " + profile, level, w, h, depth > 0 ? depth : null);
                }

            case "av01":
                {
                    var av1C = children.FirstOrDefault(c => c.Type == "av1C");
                    if (av1C.Type is null)
                    {
                        return new VideoTrack("av1", null, null, w, h, null);
                    }

                    Require(b, av1C.PayloadStart, 3);
                    var seqProfile = b[av1C.PayloadStart + 1] >> 5;
                    var level = b[av1C.PayloadStart + 1] & 0x1F;
                    var highBitDepth = (b[av1C.PayloadStart + 2] & 0x40) != 0;
                    var twelveBit = (b[av1C.PayloadStart + 2] & 0x20) != 0;
                    var profileName = seqProfile switch { 0 => "Main", 1 => "High", 2 => "Professional", _ => null };
                    return new VideoTrack("av1", profileName, level, w, h, highBitDepth ? (twelveBit ? 12 : 10) : 8);
                }

            default:
                return null; // mp4v, encv...: not supported
        }
    }

    private static AudioTrack? ParseAudioEntry(byte[] b, Box entry)
    {
        // AudioSampleEntry: 28 bytes after the header (version 0); QuickTime v1: +16, v2: +36.
        Require(b, entry.PayloadStart, 28);
        var version = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(entry.PayloadStart + 8, 2));
        var channels = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(entry.PayloadStart + 16, 2));
        var rate = (int)(BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(entry.PayloadStart + 24, 4)) >> 16);
        var childStart = entry.PayloadStart + 28 + version switch { 1 => 16, 2 => 36, _ => 0 };
        int? ch = channels > 0 ? channels : null;
        int? sr = rate > 0 ? rate : null;
        switch (entry.Type)
        {
            case "mp4a":
                {
                    var esds = childStart <= entry.End
                        ? Children(b, childStart, entry.End).FirstOrDefault(c => c.Type == "esds")
                        : default;
                    if (esds.Type is null)
                    {
                        return null;
                    }

                    var (oti, aot) = ParseEsds(b, esds);
                    return oti switch
                    {
                        0x40 or 0x66 or 0x67 or 0x68 => new AudioTrack("aac", AacProfile(aot), ch, sr),
                        0x69 or 0x6B => new AudioTrack("mp3", null, ch, sr),
                        _ => null,
                    };
                }

            case "Opus":
                return new AudioTrack("opus", null, ch, sr);
            case "fLaC":
                return new AudioTrack("flac", null, ch, sr);
            case "ac-3":
                return new AudioTrack("ac3", null, ch, sr);
            case "ec-3":
                return new AudioTrack("eac3", null, ch, sr);
            case ".mp3":
                return new AudioTrack("mp3", null, ch, sr);
            default:
                return null;
        }
    }

    private static (int Oti, int? AudioObjectType) ParseEsds(byte[] b, Box esds)
    {
        var p = esds.PayloadStart + 4; // version/flags
        var end = esds.End;
        p = ExpectDescriptor(b, p, end, 0x03, out _);
        Require(b, p, 3);
        var flags = b[p + 2];
        p += 3;
        if ((flags & 0x80) != 0)
        {
            p += 2;
        }

        if ((flags & 0x40) != 0)
        {
            Require(b, p, 1);
            p += 1 + b[p];
        }

        if ((flags & 0x20) != 0)
        {
            p += 2;
        }

        p = ExpectDescriptor(b, p, end, 0x04, out var decoderConfigLength);
        Require(b, p, 13);
        var oti = b[p];
        var configEnd = p + decoderConfigLength;
        p += 13;
        int? aot = null;
        if (p + 2 <= end && p < configEnd && b[p] == 0x05)
        {
            p = ExpectDescriptor(b, p, end, 0x05, out var dsiLength);
            if (dsiLength >= 1)
            {
                Require(b, p, 1);
                var value = b[p] >> 3;
                if (value == 31 && dsiLength >= 2)
                {
                    value = 32 + (((b[p] & 0x07) << 3) | (b[p + 1] >> 5));
                }

                aot = value;
            }
        }

        return (oti, aot);
    }

    private static int ExpectDescriptor(byte[] b, int p, int end, byte tag, out int length)
    {
        Require(b, p, 2);
        if (p >= end || b[p] != tag)
        {
            throw new FormatException("descriptor");
        }

        p++;
        length = 0;
        for (var i = 0; i < 4; i++)
        {
            Require(b, p, 1);
            var c = b[p++];
            length = (length << 7) | (c & 0x7F);
            if ((c & 0x80) == 0)
            {
                break;
            }
        }

        return p;
    }

    private static string? H264Profile(byte profile, byte compat) => profile switch
    {
        66 => (compat & 0x40) != 0 ? "Constrained Baseline" : "Baseline",
        77 => "Main",
        88 => "Extended",
        100 => "High",
        110 => "High 10",
        122 => "High 4:2:2",
        244 => "High 4:4:4 Predictive",
        _ => null,
    };

    private static string? HevcProfile(int idc) => idc switch
    {
        1 => "Main",
        2 => "Main 10",
        3 => "Main Still Picture",
        4 => "Rext",
        _ => null,
    };

    private static string? AacProfile(int? aot) => aot switch
    {
        1 => "Main",
        2 => "LC",
        5 => "HE-AAC",
        23 => "LD",
        29 => "HE-AACv2",
        39 => "ELD",
        _ => null,
    };

    private static Box? FindPrefix(byte[] b, Box parent, string type)
    {
        foreach (var child in Prefix(b, parent.PayloadStart, parent.End))
        {
            if (child.Type == type)
            {
                return child;
            }
        }

        return null;
    }

    /// <summary>Children of a box of which only the first bytes are read: the last child may be truncated.</summary>
    private static IEnumerable<Box> Prefix(byte[] b, int start, int end)
    {
        if (start < 0 || end > b.Length || start > end)
        {
            throw new FormatException("bounds");
        }

        var p = start;
        var guard = 0;
        while (p + 8 <= end)
        {
            if (++guard > 4096)
            {
                throw new FormatException("too many boxes");
            }

            long size = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p, 4));
            var type = Encoding.ASCII.GetString(b, p + 4, 4);
            var headerLength = 8;
            if (size == 1)
            {
                if (p + 16 > end)
                {
                    yield break;
                }

                size = (long)Math.Min(BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(p + 8, 8)), long.MaxValue);
                headerLength = 16;
            }
            else if (size == 0)
            {
                size = end - p;
            }

            if (size < headerLength)
            {
                throw new FormatException("box size");
            }

            // Overflow-free arithmetic: a 64-bit size close to long.MaxValue is brought back to the end of the buffer.
            var boxEnd = size >= end - p ? (long)end : p + size;
            yield return new Box(type, p, p + headerLength, (int)boxEnd);
            if (boxEnd >= end)
            {
                yield break;
            }

            p = (int)boxEnd;
        }
    }

    private static IEnumerable<Box> Children(byte[] b, int start, int end)
    {
        if (start < 0 || end > b.Length || start > end)
        {
            throw new FormatException("bounds");
        }

        var p = start;
        var guard = 0;
        while (p + 8 <= end)
        {
            if (++guard > 4096)
            {
                throw new FormatException("too many boxes");
            }

            var (size, type, headerLength) = ReadBoxHeader(b, p, end - p);
            yield return new Box(type, p, p + headerLength, (int)(p + size));
            p += (int)size;
        }
    }

    private static (long Size, string Type, int HeaderLength) ReadBoxHeader(ReadOnlySpan<byte> b, int p, long remaining)
    {
        if (remaining < 8 || b.Length - p < 8)
        {
            throw new FormatException("header");
        }

        long size = BinaryPrimitives.ReadUInt32BigEndian(b.Slice(p, 4));
        var type = Encoding.ASCII.GetString(b.Slice(p + 4, 4));
        var headerLength = 8;
        if (size == 1)
        {
            if (b.Length - p < 16)
            {
                throw new FormatException("64-bit header");
            }

            var large = BinaryPrimitives.ReadUInt64BigEndian(b.Slice(p + 8, 8));
            if (large > long.MaxValue)
            {
                throw new FormatException("size");
            }

            size = (long)large;
            headerLength = 16;
        }
        else if (size == 0)
        {
            size = remaining;
        }

        if (size < headerLength || size > remaining)
        {
            throw new FormatException("box size");
        }

        return (size, type, headerLength);
    }

    private static (long Size, string Type, int HeaderLength) ReadBoxHeader(byte[] b, int p, long remaining)
        => ReadBoxHeader(b.AsSpan(), p, remaining);

    private static void Require(byte[] b, int start, int count)
    {
        if (start < 0 || count < 0 || start + count > b.Length)
        {
            throw new FormatException("truncated");
        }
    }

    private readonly record struct Box(string Type, int Start, int PayloadStart, int End);

    private sealed record VideoTrack(string Codec, string? Profile, double? Level, int? Width, int? Height, int? BitDepth);

    private sealed record AudioTrack(string Codec, string? Profile, int? Channels, int? SampleRate);

    private sealed class ProbeState
    {
        private readonly RangeReader _reader;
        private readonly SortedList<long, byte[]> _chunks = new();

        public ProbeState(RangeReader reader) => _reader = reader;

        public int Requests { get; private set; }

        public long BytesRead { get; private set; }

        public long Total { get; private set; } = -1;

        public bool BadStatus { get; private set; }

        public ProbeResult Result(ProbeOutcome outcome, CodecInfo? codecs = null) => new(outcome, codecs, Requests, BytesRead);

        public async Task<bool> LoadAsync(long offset, int length, CancellationToken cancellationToken)
        {
            if (Requests >= MaxRequests)
            {
                return false;
            }

            if (Total >= 0)
            {
                length = (int)Math.Min(length, Total - offset);
            }

            var budget = MaxBytes - BytesRead;
            length = (int)Math.Min(length, budget);
            if (length <= 0)
            {
                return false;
            }

            Requests++;
            var response = await _reader(offset, length, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != 206 || response.RangeStart != offset || response.TotalLength is not { } total || total <= 0)
            {
                BadStatus = true;
                return false;
            }

            if (response.Data.Length > length || (Total >= 0 && total != Total))
            {
                throw new FormatException("inconsistent response");
            }

            Total = total;
            BytesRead += response.Data.Length;
            if (response.Data.Length == 0)
            {
                return false;
            }

            _chunks[offset] = response.Data;
            return true;
        }

        public long CoveredEnd(long offset)
        {
            var end = offset;
            foreach (var (start, data) in _chunks)
            {
                if (start <= end && start + data.Length > end)
                {
                    end = start + data.Length;
                }
            }

            return end;
        }

        public byte[]? Slice(long offset, int count)
        {
            if (CoveredEnd(offset) < offset + count)
            {
                return null;
            }

            var result = new byte[count];
            foreach (var (start, data) in _chunks)
            {
                var from = Math.Max(start, offset);
                var to = Math.Min(start + data.Length, offset + count);
                if (from < to)
                {
                    Array.Copy(data, from - start, result, from - offset, to - from);
                }
            }

            return result;
        }
    }
}
