using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Playback;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Playback;

/// <summary>
/// Sonde MP4 (ADR-003 §5, V7) sur des fichiers construits boîte par boîte dans le test (aucun téléchargement) :
/// faststart, non faststart, <c>moov</c> de plus de 64 Kio, HEVC, VP9, AV1, Opus ; au plus 3 requêtes et 4 Mio ;
/// réponse autre qu'un 206 direct → échec (RS-M9).
/// </summary>
public class Mp4CodecProbeTests
{
    [Fact]
    public async Task Faststart_H264Aac_OneRequest()
    {
        var file = VirtualFile.Faststart(Moov(H264Track(100, 41, 1920, 1080), AacTrack(2, 48000)), mdatSize: 10_000_000);
        var result = await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None);

        Assert.Equal(ProbeOutcome.Ok, result.Outcome);
        Assert.Equal(1, result.Requests);
        var c = result.Codecs!;
        Assert.Equal("h264", c.VideoCodec);
        Assert.Equal("High", c.VideoProfile);
        Assert.Equal(41, c.VideoLevel);
        Assert.Equal(1920, c.Width);
        Assert.Equal(1080, c.Height);
        Assert.Equal(8, c.BitDepth);
        Assert.Equal("aac", c.AudioCodec);
        Assert.Equal("LC", c.AudioProfile);
        Assert.Equal(2, c.Channels);
        Assert.Equal(48000, c.SampleRate);
    }

    [Fact]
    public async Task NotFaststart_MoovAfterALargeMdat_TwoRequests()
    {
        var file = VirtualFile.MoovAtEnd(Moov(H264Track(77, 31, 1280, 720), AacTrack(2, 44100)), mdatSize: 2_000_000_000L);
        var result = await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None);

        Assert.Equal(ProbeOutcome.Ok, result.Outcome);
        Assert.Equal(2, result.Requests);
        Assert.Equal("Main", result.Codecs!.VideoProfile);
        Assert.True(file.Offsets[1] > 2_000_000_000L); // la 2ᵉ lecture vise la fin du mdat
    }

    [Fact]
    public async Task NotFaststart_With64BitMdatSize()
    {
        var file = VirtualFile.MoovAtEnd(Moov(H264Track(100, 40, 1920, 1080)), mdatSize: 5_000_000_000L, largeSize: true);
        var result = await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None);
        Assert.Equal(ProbeOutcome.Ok, result.Outcome);
        Assert.Null(result.Codecs!.AudioCodec);
    }

    [Fact]
    public async Task MoovLargerThan64KiB_AtTheEnd_ThreeRequests_Within4MiB()
    {
        var file = VirtualFile.MoovAtEnd(Moov(Padding(300_000), H264Track(100, 41, 1920, 1080), AacTrack(2, 48000)), mdatSize: 50_000_000);
        var result = await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None);

        Assert.Equal(ProbeOutcome.Ok, result.Outcome);
        Assert.Equal(3, result.Requests);
        Assert.True(result.BytesRead <= Mp4CodecProbe.MaxBytes);
        Assert.Equal(result.BytesRead, file.BytesServed);
    }

    [Fact]
    public async Task MoovLargerThan64KiB_Faststart_TwoRequests()
    {
        var file = VirtualFile.Faststart(Moov(Padding(200_000), H264Track(100, 41, 1920, 1080)), mdatSize: 1000);
        var result = await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None);
        Assert.Equal(ProbeOutcome.Ok, result.Outcome);
        Assert.Equal(2, result.Requests);
    }

    [Fact]
    public async Task MoovOver4MiB_IsRefused_WithoutReadingIt()
    {
        var file = VirtualFile.MoovAtEnd(Moov(Padding(5 * 1024 * 1024), H264Track(100, 41, 1920, 1080)), mdatSize: 10_000_000);
        var result = await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None);
        Assert.Equal(ProbeOutcome.TooLarge, result.Outcome);
        Assert.True(result.Requests <= Mp4CodecProbe.MaxRequests);
        Assert.True(file.BytesServed <= Mp4CodecProbe.MaxBytes);
    }

    [Fact]
    public async Task MoovOver4MiB_VideoTrackFirst_AudioBeyondTheCap_VideoReadAndAudioAssumed()
    {
        // Vidéo de plusieurs heures : tables d'échantillons de la piste vidéo de plusieurs Mio avant la piste audio.
        var videoWithBigTables = H264TrackWithTables(100, 41, 1920, 1080, 6 * 1024 * 1024);
        var file = VirtualFile.MoovAtEnd(Moov(videoWithBigTables, AacTrack(2, 48000)), mdatSize: 4_000_000_000L);
        var result = await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None);

        Assert.Equal(ProbeOutcome.Ok, result.Outcome);
        Assert.Equal(3, result.Requests);
        Assert.True(file.BytesServed <= Mp4CodecProbe.MaxBytes);
        Assert.Equal("h264", result.Codecs!.VideoCodec);
        Assert.Equal("High", result.Codecs.VideoProfile);
        Assert.True(result.Codecs.AudioAssumed);
        Assert.Equal("aac", result.Codecs.AudioCodec);
    }

    [Fact]
    public async Task MoovOver4MiB_BothTracksWithinTheCap_BothRead()
    {
        var file = VirtualFile.Faststart(Moov(H264Track(100, 41, 1920, 1080), AacTrack(2, 48000), Padding(6 * 1024 * 1024)), mdatSize: 1000);
        var result = await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None);
        Assert.Equal(ProbeOutcome.Ok, result.Outcome);
        Assert.False(result.Codecs!.AudioAssumed);
        Assert.Equal("LC", result.Codecs.AudioProfile);
        Assert.Equal(1, result.Requests); // les deux stsd tiennent dans la première lecture de 64 Kio
    }

    [Fact]
    public async Task MoovNeedingAFourthRequest_IsRefused()
    {
        // ftyp, mdat, free (100 Kio), mdat, moov : il faudrait 4 lectures.
        var boxes = new List<(string Type, long Size)> { ("mdat", 10_000_000), ("free", 100_000), ("mdat", 10_000_000) };
        var file = VirtualFile.Custom(boxes, Moov(H264Track(100, 41, 1920, 1080)));
        var result = await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None);
        Assert.NotEqual(ProbeOutcome.Ok, result.Outcome);
        Assert.Equal(Mp4CodecProbe.MaxRequests, file.Requests);
    }

    [Fact]
    public async Task Hevc_Main10()
    {
        var file = VirtualFile.Faststart(Moov(HevcTrack(2, 120, 10), AacTrack(2, 48000)), 1000);
        var c = (await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None)).Codecs!;
        Assert.Equal("hevc", c.VideoCodec);
        Assert.Equal("Main 10", c.VideoProfile);
        Assert.Equal(120, c.VideoLevel);
        Assert.Equal(10, c.BitDepth);
    }

    [Fact]
    public async Task Vp9()
    {
        var file = VirtualFile.Faststart(Moov(Vp9Track(), OpusTrack()), 1000);
        var c = (await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None)).Codecs!;
        Assert.Equal("vp9", c.VideoCodec);
        Assert.Equal("Profile 0", c.VideoProfile);
        Assert.Equal("opus", c.AudioCodec);
    }

    [Fact]
    public async Task Av1()
    {
        var file = VirtualFile.Faststart(Moov(Av1Track(), AacTrack(6, 48000)), 1000);
        var c = (await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None)).Codecs!;
        Assert.Equal("av1", c.VideoCodec);
        Assert.Equal("Main", c.VideoProfile);
        Assert.Equal(6, c.Channels);
    }

    [Fact]
    public async Task Mp3InMp4()
    {
        var file = VirtualFile.Faststart(Moov(H264Track(66, 30, 640, 360, constrained: true), AacTrack(2, 44100, oti: 0x6B)), 1000);
        var c = (await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None)).Codecs!;
        Assert.Equal("Constrained Baseline", c.VideoProfile);
        Assert.Equal("mp3", c.AudioCodec);
    }

    [Fact]
    public async Task UnknownVideoCodec_IsUnsupported()
    {
        var file = VirtualFile.Faststart(Moov(Track("vide", Box("mp4v", new byte[78]))), 1000);
        Assert.Equal(ProbeOutcome.Unsupported, (await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task NoMoov_IsUnsupported()
    {
        var file = VirtualFile.Custom(new List<(string, long)> { ("mdat", 1000) }, moov: null);
        Assert.Equal(ProbeOutcome.Unsupported, (await Mp4CodecProbe.ProbeAsync(file.Reader, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task BoxLargerThanTheFile_IsMalformed()
    {
        var bytes = Concat(Box("ftyp", Encoding.ASCII.GetBytes("isom\0\0\0\0")), BigEndian32(1_000_000), Encoding.ASCII.GetBytes("moov"));
        RangeReader reader = (offset, length, _) => Task.FromResult(new RangeReadResult(206, offset, bytes.Length, bytes.Skip((int)offset).Take(length).ToArray()));
        Assert.Equal(ProbeOutcome.Malformed, (await Mp4CodecProbe.ProbeAsync(reader, CancellationToken.None)).Outcome);
    }

    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(long.MaxValue - 8)]
    public async Task ChildBoxWithA64BitSizeNearLongMaxValue_IsRejected_WithoutOverflowOrException(long childSize)
    {
        // Revue L7, I1 : p + size ne doit jamais déborder (arithmétique vérifiée), quelle que soit la taille annoncée.
        var child = Concat(BigEndian32(1), Encoding.ASCII.GetBytes("trak"), BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(childSize)), new byte[16]);
        var bytes = Concat(Box("ftyp", Encoding.ASCII.GetBytes("isom\0\0\0\0")), BigEndian32(200_000), Encoding.ASCII.GetBytes("moov"), child, new byte[200_000]);
        RangeReader reader = (offset, length, _) => Task.FromResult(new RangeReadResult(206, offset, bytes.Length, bytes.Skip((int)offset).Take(length).ToArray()));
        var result = await Mp4CodecProbe.ProbeAsync(reader, CancellationToken.None);

        // Le dernier enfant d'un moov tronqué peut légitimement dépasser le tampon : jamais de codecs, jamais d'exception.
        Assert.Contains(result.Outcome, new[] { ProbeOutcome.Malformed, ProbeOutcome.Unsupported });
        Assert.Null(result.Codecs);
        Assert.InRange(result.Requests, 1, Mp4CodecProbe.MaxRequests);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(302)]
    [InlineData(403)]
    public async Task NonPartialContent_FailsTheProbe(int status)
    {
        RangeReader reader = (offset, length, _) => Task.FromResult(new RangeReadResult(status, null, null, Array.Empty<byte>()));
        var result = await Mp4CodecProbe.ProbeAsync(reader, CancellationToken.None);
        Assert.Equal(ProbeOutcome.NotPartialContent, result.Outcome);
        Assert.Equal(1, result.Requests);
    }

    [Fact]
    public async Task PartialContent_AtTheWrongOffset_FailsTheProbe()
    {
        var file = VirtualFile.MoovAtEnd(Moov(H264Track(100, 41, 1920, 1080)), 10_000_000);
        RangeReader reader = async (offset, length, ct) =>
        {
            var r = await file.Reader(offset, length, ct);
            return offset == 0 ? r : r with { RangeStart = 0 };
        };
        Assert.Equal(ProbeOutcome.NotPartialContent, (await Mp4CodecProbe.ProbeAsync(reader, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task ResponseLongerThanRequested_IsMalformed()
    {
        RangeReader reader = (offset, length, _) => Task.FromResult(new RangeReadResult(206, offset, 10_000_000, new byte[length + 1]));
        Assert.Equal(ProbeOutcome.Malformed, (await Mp4CodecProbe.ProbeAsync(reader, CancellationToken.None)).Outcome);
    }

    // ---- Construction de fichiers MP4 -------------------------------------------------------------------------

    private static byte[] Box(string type, params byte[][] payload)
    {
        var body = Concat(payload);
        return Concat(BigEndian32(8 + body.Length), Encoding.ASCII.GetBytes(type), body);
    }

    private static byte[] FullBox(string type, params byte[][] payload) => Box(type, Concat(new byte[4], Concat(payload)));

    private static byte[] Moov(params byte[][] children) => Box("moov", children);

    private static byte[] Padding(int size) => Box("free", new byte[size - 8]);

    private static byte[] Track(string handler, byte[] sampleEntry)
    {
        var hdlr = FullBox("hdlr", new byte[4], Encoding.ASCII.GetBytes(handler), new byte[12], new byte[] { 0 });
        var stsd = FullBox("stsd", BigEndian32(1), sampleEntry);
        return Box("trak", Box("tkhd", new byte[84]), Box("mdia", Box("mdhd", new byte[24]), hdlr, Box("minf", Box("stbl", stsd))));
    }

    private static byte[] VisualEntry(string fourcc, int width, int height, params byte[][] children)
    {
        var fixedPart = new byte[78];
        BinaryPrimitives.WriteUInt16BigEndian(fixedPart.AsSpan(24), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(fixedPart.AsSpan(26), (ushort)height);
        return Box(fourcc, fixedPart, Concat(children));
    }

    private static byte[] AudioEntry(string fourcc, int channels, int rate, params byte[][] children)
    {
        var fixedPart = new byte[28];
        BinaryPrimitives.WriteUInt16BigEndian(fixedPart.AsSpan(16), (ushort)channels);
        BinaryPrimitives.WriteUInt32BigEndian(fixedPart.AsSpan(24), (uint)rate << 16);
        return Box(fourcc, fixedPart, Concat(children));
    }

    private static byte[] H264Track(byte profile, byte level, int width, int height, bool constrained = false)
        => Track("vide", VisualEntry("avc1", width, height, Box("avcC", new byte[] { 1, profile, (byte)(constrained ? 0x40 : 0), level, 0xFF, 0xE1 })));

    private static byte[] H264TrackWithTables(byte profile, byte level, int width, int height, int tableBytes)
    {
        var entry = VisualEntry("avc1", width, height, Box("avcC", new byte[] { 1, profile, 0, level, 0xFF, 0xE1 }));
        var hdlr = FullBox("hdlr", new byte[4], Encoding.ASCII.GetBytes("vide"), new byte[12], new byte[] { 0 });
        var stbl = Box("stbl", FullBox("stsd", BigEndian32(1), entry), FullBox("stsz", new byte[tableBytes]));
        return Box("trak", Box("tkhd", new byte[84]), Box("mdia", Box("mdhd", new byte[24]), hdlr, Box("minf", stbl)));
    }

    private static byte[] HevcTrack(byte profileIdc, byte level, int depth)
    {
        var hvcC = new byte[23];
        hvcC[0] = 1;
        hvcC[1] = profileIdc;
        hvcC[12] = level;
        hvcC[17] = (byte)(0xF8 | (depth - 8));
        return Track("vide", VisualEntry("hvc1", 3840, 2160, Box("hvcC", hvcC)));
    }

    private static byte[] Vp9Track()
        => Track("vide", VisualEntry("vp09", 1920, 1080, FullBox("vpcC", new byte[] { 0, 31, 0x80, 1, 1, 1, 0, 0 })));

    private static byte[] Av1Track()
        => Track("vide", VisualEntry("av01", 1920, 1080, Box("av1C", new byte[] { 0x81, 0x08, 0x0C, 0 })));

    private static byte[] OpusTrack() => Track("soun", AudioEntry("Opus", 2, 48000, Box("dOps", new byte[11])));

    private static byte[] AacTrack(int channels, int rate, byte oti = 0x40)
    {
        var dsi = new byte[] { 0x05, 0x02, 0x11, 0x90 }; // AudioObjectType 2 (LC)
        var dcd = Concat(new byte[] { 0x04, (byte)(13 + dsi.Length), oti, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, dsi);
        var es = Concat(new byte[] { 0x03, (byte)(3 + dcd.Length), 0, 1, 0 }, dcd);
        return Track("soun", AudioEntry("mp4a", channels, rate, FullBox("esds", es)));
    }

    private static byte[] BigEndian32(int value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)value);
        return b;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        using var stream = new MemoryStream();
        foreach (var part in parts)
        {
            stream.Write(part);
        }

        return stream.ToArray();
    }

    /// <summary>Fichier virtuel : en-têtes réels, charges utiles de mdat/free nulles générées à la demande, Range 206.</summary>
    private sealed class VirtualFile
    {
        private readonly List<(long Offset, byte[]? Bytes, long Length)> _segments = new();

        public List<long> Offsets { get; } = new();

        public int Requests => Offsets.Count;

        public long BytesServed { get; private set; }

        public long Total => _segments.Sum(s => s.Length);

        public RangeReader Reader => (offset, length, _) =>
        {
            Offsets.Add(offset);
            var count = (int)Math.Min(length, Total - offset);
            var data = new byte[Math.Max(0, count)];
            foreach (var (start, bytes, len) in _segments)
            {
                if (bytes is null)
                {
                    continue;
                }

                var from = Math.Max(start, offset);
                var to = Math.Min(start + len, offset + count);
                if (from < to)
                {
                    Array.Copy(bytes, from - start, data, from - offset, to - from);
                }
            }

            BytesServed += data.Length;
            return Task.FromResult(new RangeReadResult(206, offset, Total, data));
        };

        public static VirtualFile Faststart(byte[] moov, long mdatSize)
        {
            var file = new VirtualFile();
            file.Add(Ftyp());
            file.Add(moov);
            file.AddEmptyBox("mdat", mdatSize, false);
            return file;
        }

        public static VirtualFile MoovAtEnd(byte[] moov, long mdatSize, bool largeSize = false)
        {
            var file = new VirtualFile();
            file.Add(Ftyp());
            file.AddEmptyBox("mdat", mdatSize, largeSize);
            file.Add(moov);
            return file;
        }

        public static VirtualFile Custom(List<(string Type, long Size)> boxes, byte[]? moov)
        {
            var file = new VirtualFile();
            file.Add(Ftyp());
            foreach (var (type, size) in boxes)
            {
                file.AddEmptyBox(type, size, false);
            }

            if (moov is not null)
            {
                file.Add(moov);
            }

            return file;
        }

        private static byte[] Ftyp() => Box("ftyp", Encoding.ASCII.GetBytes("isom"), new byte[4], Encoding.ASCII.GetBytes("isomavc1"));

        private void Add(byte[] bytes) => _segments.Add((Total, bytes, bytes.Length));

        private void AddEmptyBox(string type, long size, bool largeSize)
        {
            byte[] header;
            if (largeSize || size > uint.MaxValue)
            {
                header = new byte[16];
                BinaryPrimitives.WriteUInt32BigEndian(header, 1);
                Encoding.ASCII.GetBytes(type).CopyTo(header, 4);
                BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(8), (ulong)size);
            }
            else
            {
                header = new byte[8];
                BinaryPrimitives.WriteUInt32BigEndian(header, (uint)size);
                Encoding.ASCII.GetBytes(type).CopyTo(header, 4);
            }

            Add(header);
            _segments.Add((Total, null, size - header.Length));
        }
    }
}
