using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Jellyfin.Plugin.Odysee.Playback;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Playback;

/// <summary>
/// Rappel dynamique (ADR-003 §2, §5) : aucun appel réseau sans réservation ; sous réservation, résolution RSS puis
/// sonde bornée, codecs conservés ; sonde sans 206 → URL signée non mise en cache (RS-M9).
/// </summary>
public sealed class DynamicSourceFactoryTests : IDisposable
{
    private static readonly Guid _itemId = Guid.Parse("f616ce4b-60d8-8763-9b5d-a5cc1338cef7");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "odysee-dsf-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _disposables = new();

    // Canal privé de test : emplacement 0 (génération tirée au hasard à l'affectation), Id externe fixé par Create().
    private string _externalId = ItemIdentity.ComputeSlotItemExternalId(TestKeys.Sequential(), "s00g1", Claims.FreeId);

    public void Dispose()
    {
        foreach (var d in _disposables)
        {
            d.Dispose();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public async Task WithoutReservation_NoNetworkCall_FallbackSource()
    {
        var s = Create();
        var source = Assert.Single(await s.Factory.GetMediaSourcesAsync(_externalId, CancellationToken.None));
        Assert.Empty(s.Odysee.Requests);
        Assert.Empty(s.Cdn.Requests);
        Assert.Equal("http://127.0.0.1:8096" + RelayAddress.RelayRoute + Claims.FreeId, source.Path);
        Assert.False(source.IsRemote);
        Assert.StartsWith(RelayMarker.Prefix, source.RequiredHttpHeaders["User-Agent"], StringComparison.Ordinal);
        Assert.Equal("h264", source.MediaStreams[0].Codec);
    }

    [Fact]
    public async Task UnavailableItem_NoSource_NoNetworkCall_EvenWithReservation()
    {
        var s = Create(unavailable: true);
        s.Limiter.TryReserve("u", Claims.FreeId);
        Assert.Empty(await s.Factory.GetMediaSourcesAsync(_externalId, CancellationToken.None));
        Assert.Empty(s.Odysee.Requests);
    }

    [Fact]
    public async Task UnknownOrForgedExternalId_NoSource()
    {
        var s = Create();
        Assert.Empty(await s.Factory.GetMediaSourcesAsync("forged", CancellationToken.None));
    }

    [Fact]
    public async Task WithReservation_ProbesOnce_ThenUsesTheStoredCodecs()
    {
        var s = Create();
        s.Limiter.TryReserve("u", Claims.FreeId);
        var first = Assert.Single(await s.Factory.GetMediaSourcesAsync(_externalId, CancellationToken.None));
        Assert.Equal("hevc", first.MediaStreams[0].Codec);
        Assert.Single(s.Odysee.Requests, r => r.Request.RequestUri!.Host == "odysee.com");
        Assert.InRange(s.Cdn.Requests.Count, 1, Mp4CodecProbe.MaxRequests);
        Assert.All(s.Cdn.Requests, r => Assert.NotNull(r.Request.Headers.Range));

        var cdnBefore = s.Cdn.Requests.Count;
        var odyseeBefore = s.Odysee.Requests.Count;
        var second = Assert.Single(await s.Factory.GetMediaSourcesAsync(_externalId, CancellationToken.None));
        Assert.Equal("hevc", second.MediaStreams[0].Codec);
        Assert.Equal(cdnBefore, s.Cdn.Requests.Count);
        Assert.Equal(odyseeBefore, s.Odysee.Requests.Count);

        // L'URL validée par le 206 de la sonde est réutilisée par le relais : aucun claim distinct en plus.
        Assert.True((await s.Resolver.ResolveAsync(Claims.FreeId, true, CancellationToken.None)).FromCache);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Found)]
    public async Task ProbeWithout206_NoReadableSource_NoCachedUrl_AndNoRelay(HttpStatusCode status)
    {
        var s = Create(cdnStatus: status);
        s.Limiter.TryReserve("u", Claims.FreeId);
        Assert.Empty(await s.Factory.GetMediaSourcesAsync(_externalId, CancellationToken.None));
        Assert.Single(s.Cdn.Requests);
        Assert.True(s.Resolver.HasProbeFailed(Claims.FreeId));
        Assert.Equal(PlaybackOutcome.GuardRefused, s.Http.HttpContext!.Items[PlaybackGate.OutcomeItemKey]);

        // Revue L7, F1 : ni nouvelle source ni nouvelle sonde, ni URL pour le relais.
        var rssBefore = s.Odysee.Requests.Count;
        Assert.Empty(await s.Factory.GetMediaSourcesAsync(_externalId, CancellationToken.None));
        Assert.Equal(SignedUrlStatus.ProbeFailed, (await s.Resolver.ResolveAsync(Claims.FreeId, true, CancellationToken.None)).Status);
        Assert.Equal(rssBefore, s.Odysee.Requests.Count);
        Assert.Single(s.Cdn.Requests);
    }

    [Fact]
    public async Task LoopbackEndpoint_Answers404_WhileTheProbeHasNotGotA206_Then302AfterTheMemory()
    {
        var s = Create(cdnStatus: HttpStatusCode.OK);
        s.Limiter.TryReserve("u", Claims.FreeId);
        Assert.Empty(await s.Factory.GetMediaSourcesAsync(_externalId, CancellationToken.None));

        var tickets = new RelayTicketStore(s.Time);
        var controller = Controller(s, tickets);
        tickets.Issue(Claims.FreeId, "u");
        var rssBefore = s.Odysee.Requests.Count;
        Assert.IsType<NotFoundResult>(await controller.Relay(Claims.FreeId, CancellationToken.None));
        Assert.Equal(rssBefore, s.Odysee.Requests.Count);

        s.Time.Now += s.Limiter.Options.ProbeFailureMemory + TimeSpan.FromSeconds(1);
        s.Limiter.TryReserve("u", Claims.FreeId);
        controller = Controller(s, tickets);
        tickets.Issue(Claims.FreeId, "u");
        Assert.IsType<RedirectResult>(await controller.Relay(Claims.FreeId, CancellationToken.None));
    }

    [Fact]
    public async Task MasterSwitchOff_NoSource_NoNetworkCall_AndRelayAnswers404()
    {
        var settings = new FakeSettings { Enabled = false };
        var s = Create(settings: settings);
        s.Limiter.TryReserve("u", Claims.FreeId);
        Assert.Empty(await s.Factory.GetMediaSourcesAsync(_externalId, CancellationToken.None));
        Assert.Empty(s.Odysee.Requests);
        Assert.Empty(s.Cdn.Requests);

        var tickets = new RelayTicketStore(s.Time);
        tickets.Issue(Claims.FreeId, "u");
        Assert.IsType<NotFoundResult>(await Controller(s, tickets, settings).Relay(Claims.FreeId, CancellationToken.None));
        Assert.Empty(s.Odysee.Requests);

        settings.Enabled = true;
        Assert.Single(await s.Factory.GetMediaSourcesAsync(_externalId, CancellationToken.None));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task ProbeWithoutCodecs_RefusesPlaybackOnlyWhenTheOptionIsOn(bool refuse, int expectedSources)
    {
        var metrics = new Jellyfin.Plugin.Odysee.Diagnostics.PluginMetrics();
        var s = Create(settings: new FakeSettings { RefuseUnverifiedCodec = refuse }, metrics: metrics, cdnFile: new byte[40]);
        s.Limiter.TryReserve("u", Claims.FreeId);
        Assert.Equal(expectedSources, (await s.Factory.GetMediaSourcesAsync(_externalId, CancellationToken.None)).Count());
        Assert.Equal(refuse ? 1 : 0, metrics.Snapshot().Counters[Jellyfin.Plugin.Odysee.Diagnostics.PluginCounter.CodecRefusedUnverified]);
        Assert.Equal(1, metrics.Snapshot().Counters[Jellyfin.Plugin.Odysee.Diagnostics.PluginCounter.CodecUnverified]);
    }

    [Fact]
    public async Task RefuseUnverifiedCodec_DoesNotRefuseWhenNoProbeWasAttempted()
    {
        var s = Create(settings: new FakeSettings { RefuseUnverifiedCodec = true });
        Assert.Single(await s.Factory.GetMediaSourcesAsync(_externalId, CancellationToken.None));
        Assert.Empty(s.Cdn.Requests);
    }

    private static RelayController Controller(Setup s, RelayTicketStore tickets, Jellyfin.Plugin.Odysee.Configuration.IOdyseeSettings? settings = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Host = new HostString(s.Address.Current().Host);
        context.Request.Headers["User-Agent"] = s.Marker.BuildUserAgent(Claims.FreeId);
        return new RelayController(s.Address, s.Marker, tickets, s.Resolver, s.Codecs, NullLogger<RelayController>.Instance, null, settings)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = context },
        };
    }

    [Fact]
    public async Task GuardRefusal_IsAnEmptyList_AndIsRemembered()
    {
        var claim = Claims.Free();
        claim.Value!.Tags = new() { "c:members-only" };
        var s = Create(claim: claim);
        s.Limiter.TryReserve("u", Claims.FreeId);
        Assert.Empty(await s.Factory.GetMediaSourcesAsync(_externalId, CancellationToken.None));
        Assert.True(s.Gate.WasRefusedByGuard(Claims.FreeId));
        Assert.DoesNotContain(s.Odysee.Requests, r => r.Request.RequestUri!.Host == "odysee.com");
        Assert.Equal(PlaybackOutcome.GuardRefused, s.Http.HttpContext!.Items[PlaybackGate.OutcomeItemKey]);
    }

    private sealed record Setup(
        DynamicSourceFactory Factory,
        RateLimiter Limiter,
        SignedUrlResolver Resolver,
        PlaybackGate Gate,
        FakeHttpMessageHandler Odysee,
        FakeHttpMessageHandler Cdn,
        HttpContextAccessor Http,
        FixedTimeProvider Time,
        RelayMarker Marker,
        RelayAddress Address,
        CodecStore Codecs);

    private Setup Create(bool unavailable = false, HttpStatusCode cdnStatus = HttpStatusCode.PartialContent, Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models.OdyseeClaim? claim = null, Jellyfin.Plugin.Odysee.Configuration.IOdyseeSettings? settings = null, Jellyfin.Plugin.Odysee.Diagnostics.PluginMetrics? metrics = null, byte[]? cdnFile = null)
    {
        var time = new FixedTimeProvider(Claims.Now);
        var library = Proxy.Create<ILibraryManager>((_, _) => null);
        var fixture = new PrivateFixture(library);
        _externalId = fixture.ExternalId(Claims.FreeId);
        var lookup = fixture.Lookup;
        var video = new Video
        {
            Id = _itemId,
            Name = "Titre",
            ChannelId = Guid.Empty,
            ExternalId = _externalId,
            Tags = unavailable ? new[] { ContentPolicy.UnavailableTag } : Array.Empty<string>(),
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ItemIdentity.ProviderKey] = Claims.FreeId },
        };
        ((Proxy)(object)library).Handler = (method, args) => method.Name switch
        {
            "GetNewItemId" => ItemIdentity.ComputeNewItemId((string)args![0]!, ((Type)args[1]!).FullName!),
            "GetItemList" when args?[0] is InternalItemsQuery q && q.ExternalId == _externalId && q.ChannelIds.Contains(fixture.ChannelId) => new List<BaseItem> { video },
            "GetItemList" => new List<BaseItem>(),
            _ => null,
        };
        video.ChannelId = fixture.ChannelId;

        var exp = Claims.Now.ToUnixTimeSeconds() + 600;
        var odysee = new FakeHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "odysee.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://player.odycdn.com/v6/streams/" + Claims.FreeId + "/786fca.mp4?rss_exp=" + exp + "&rss_sig=S");
                return redirect;
            }

            return Claims.Json(Claims.ClaimSearchJson(claim ?? Claims.Free()));
        });
        var file = cdnFile ?? Mp4Fixture.FaststartHevc();
        var cdn = new FakeHttpMessageHandler((req, _) =>
        {
            if (cdnStatus != HttpStatusCode.PartialContent)
            {
                return new HttpResponseMessage(cdnStatus) { Content = new ByteArrayContent(new byte[16]) };
            }

            var range = req.Headers.Range!.Ranges.Single();
            var from = (int)range.From!.Value;
            var to = (int)Math.Min(range.To!.Value, file.Length - 1);
            var content = new ByteArrayContent(file[from..(to + 1)]);
            content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, file.Length);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        });

        var factory = new FakeHttpClientFactory(odysee);
        var limiter = new RateLimiter(time: time);
        var resolver = new SignedUrlResolver(
            new SdkProxyClient(factory, NullLogger<SdkProxyClient>.Instance, time),
            new RssStreamLocator(factory, NullLogger<RssStreamLocator>.Instance, time),
            limiter,
            new RedirectTargetValidator((_, _) => Task.FromResult(new[] { IPAddress.Parse("104.18.0.1") }), OdyseeUrls.AllowedRedirectHosts),
            NullLogger<SignedUrlResolver>.Instance,
            time: time);
        var disk = new DiskCache(_root, 10_000_000, NullLogger<DiskCache>.Instance, time);
        var gate = new PlaybackGate(lookup, new TestVerifier(), time);
        var marker = new RelayMarker(time);
        var probe = new ProbeHttpClient(cdn);
        _disposables.Add(disk);
        _disposables.Add(gate);
        _disposables.Add(marker);
        _disposables.Add(probe);

        var network = Proxy.Create<INetworkManager>((m, _) => m.Name == "GetAllBindInterfaces" ? new List<MediaBrowser.Model.Net.IPData>() : null);
        var appHost = Proxy.Create<IServerApplicationHost>((m, _) => m.Name == "get_HttpPort" ? 8096 : null);
        var config = Proxy.Create<IServerConfigurationManager>((m, _) => m.Name == "GetConfiguration" ? new NetworkConfiguration() : null);
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var codecs = new CodecStore(disk);
        var address = new RelayAddress(network, appHost, config);
        var sources = new DynamicSourceFactory(
            gate,
            limiter,
            resolver,
            codecs,
            probe,
            address,
            marker,
            http,
            NullLogger<DynamicSourceFactory>.Instance,
            metrics,
            settings);
        return new Setup(sources, limiter, resolver, gate, odysee, cdn, http, time, marker, address, codecs);
    }
}

/// <summary>Petit MP4 faststart HEVC + AAC construit en mémoire.</summary>
internal static class Mp4Fixture
{
    public static byte[] FaststartHevc()
    {
        static byte[] Be32(int v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };
        static byte[] Box(string type, params byte[][] parts)
        {
            var body = parts.SelectMany(p => p).ToArray();
            return Be32(8 + body.Length).Concat(System.Text.Encoding.ASCII.GetBytes(type)).Concat(body).ToArray();
        }

        static byte[] Full(string type, params byte[][] parts) => Box(type, new[] { new byte[4] }.Concat(parts).ToArray());
        static byte[] Track(string handler, byte[] entry)
            => Box("trak", Box("mdia", Full("hdlr", new byte[4], System.Text.Encoding.ASCII.GetBytes(handler), new byte[13]), Box("minf", Box("stbl", Full("stsd", Be32(1), entry)))));

        var visual = new byte[78];
        visual[24] = 0x0F;
        visual[25] = 0x00; // 3840
        visual[26] = 0x08;
        visual[27] = 0x70; // 2160
        var hvcC = new byte[23];
        hvcC[1] = 1;
        hvcC[12] = 150;
        hvcC[17] = 0xF8;
        var audio = new byte[28];
        audio[17] = 2;
        audio[24] = 0xBB;
        audio[25] = 0x80; // 48000
        var esds = Full("esds", new byte[] { 0x03, 0x16, 0, 1, 0, 0x04, 0x11, 0x40, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x05, 0x02, 0x11, 0x90 });
        var moov = Box("moov", Track("vide", Box("hvc1", visual, Box("hvcC", hvcC))), Track("soun", Box("mp4a", audio, esds)));
        var ftyp = Box("ftyp", System.Text.Encoding.ASCII.GetBytes("isom"), new byte[4]);
        var mdat = Box("mdat", new byte[1000]);
        return ftyp.Concat(moov).Concat(mdat).ToArray();
    }
}
