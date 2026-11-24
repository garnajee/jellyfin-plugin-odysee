using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Jellyfin.Plugin.Odysee.Playback;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Channels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests;

/// <summary>Composition : les clients nommés ne suivent AUCUNE redirection (ADR-001 §4) et les services se résolvent.</summary>
public class PluginServiceRegistratorTests
{
    private static ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache(); // fourni par l'hôte en production (ApplicationHost.cs, v12.4)
        new PluginServiceRegistrator().RegisterServices(services, null!);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = false, ValidateScopes = true });
    }

    [Theory]
    [InlineData(OdyseeConstants.HttpClientName)]
    [InlineData(OdyseeConstants.HttpClientNoRedirectName)]
    public void NamedClients_NeverFollowRedirects(string name)
    {
        using var provider = Build();
        var factory = provider.GetRequiredService<IHttpMessageHandlerFactory>();

        var handler = factory.CreateHandler(name);
        var sawThrottle = false;
        while (handler is DelegatingHandler delegating)
        {
            sawThrottle |= delegating is OdyseeThrottleHandler;
            handler = delegating.InnerHandler ?? throw new InvalidOperationException("chaîne sans gestionnaire primaire");
        }

        var primary = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(primary.AllowAutoRedirect);
        Assert.True(sawThrottle);
    }

    [Theory]
    [InlineData(OdyseeConstants.HttpClientName)]
    [InlineData(OdyseeConstants.HttpClientNoRedirectName)]
    public void NamedClients_BoundTheResponseBuffer(string name)
    {
        using var provider = Build();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        Assert.Equal(8L * 1024 * 1024, client.MaxResponseContentBufferSize);
    }

    [Fact]
    public void OdyseeServices_Resolve_FromTheContainer()
    {
        using var provider = Build();
        Assert.IsType<SdkProxyClient>(provider.GetRequiredService<IOdyseeCatalogApi>());
        Assert.IsType<LighthouseClient>(provider.GetRequiredService<IOdyseeTextSearchApi>());
        Assert.IsType<RssStreamLocator>(provider.GetRequiredService<IOdyseeStreamLocator>());
        Assert.NotNull(provider.GetRequiredService<FolderCatalog>());
        Assert.NotNull(provider.GetRequiredService<SignedUrlResolver>());
        Assert.NotNull(provider.GetRequiredService<RateLimiter>());
        Assert.NotNull(provider.GetRequiredService<RelayTicketStore>());
    }

    [Fact]
    public void Clients_AreSingletons_SoTheCircuitBreakerIsShared()
    {
        using var provider = Build();
        Assert.Same(provider.GetRequiredService<IOdyseeCatalogApi>(), provider.GetRequiredService<IOdyseeCatalogApi>());
        Assert.Same(provider.GetRequiredService<IOdyseeStreamLocator>(), provider.GetRequiredService<IOdyseeStreamLocator>());
    }

    /// <summary>
    /// Jellyfin construit <see cref="IChannelManager"/> avec <c>IEnumerable&lt;IChannel&gt;</c>
    /// (<c>src/Jellyfin.LiveTv/Channels/ChannelManager.cs</c>, v12.4) : aucun service atteignable depuis le
    /// constructeur du canal ne doit injecter <see cref="IChannelManager"/>, sinon le serveur ne démarre pas
    /// (dépendance circulaire, constatée en conteneur le 2026-11-23).
    /// </summary>
    [Fact]
    public void ChannelConstructionGraph_NeverInjectsChannelManager()
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, null!);
        var implementations = services
            .Where(d => d.ImplementationType is not null)
            .GroupBy(d => d.ServiceType)
            .ToDictionary(g => g.Key, g => g.Last().ImplementationType!);

        var visited = new HashSet<Type>();
        var path = new Stack<string>();
        void Visit(Type type)
        {
            if (!visited.Add(type))
            {
                return;
            }

            foreach (var ctor in type.GetConstructors())
            {
                foreach (var parameter in ctor.GetParameters())
                {
                    var dependency = parameter.ParameterType;
                    Assert.False(
                        dependency == typeof(IChannelManager),
                        $"{type.Name} injecte IChannelManager ({string.Join(" <- ", path.Reverse().Append(type.Name))}) : dépendance circulaire au démarrage de Jellyfin");
                    var next = implementations.TryGetValue(dependency, out var impl) ? impl
                        : dependency.Assembly == typeof(OdyseeChannel).Assembly && !dependency.IsInterface && !dependency.IsAbstract ? dependency
                        : null;
                    if (next is not null)
                    {
                        path.Push(type.Name);
                        Visit(next);
                        path.Pop();
                    }
                }
            }
        }

        Visit(typeof(OdyseeChannel));
        Assert.Contains(typeof(RetentionHost), visited); // le graphe parcouru atteint bien le maillon fautif d'origine
    }
}

/// <summary>Revue sécurité v0.2 (M1) : les défenses optionnelles des constructeurs sont branchées en production.</summary>
public sealed class PrivateChannelWiringTests : IDisposable
{
    private readonly string _data = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "odysee-wiring-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (System.IO.Directory.Exists(_data))
        {
            System.IO.Directory.Delete(_data, true);
        }
    }

    [Fact]
    public void Production_BindsRegistriesToTheSlotScope_AndVerifiesItemScopes()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        new PluginServiceRegistrator().RegisterServices(services, null!);
        services.AddSingleton(Jellyfin.Plugin.Odysee.Tests.Playback.Proxy.Create<MediaBrowser.Controller.Library.ILibraryManager>((_, _) => null));
        services.AddSingleton(Jellyfin.Plugin.Odysee.Tests.Playback.Proxy.Create<MediaBrowser.Common.Configuration.IApplicationPaths>(
            (method, _) => method.Name == "get_DataPath" ? _data : null));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = false, ValidateScopes = true });

        Assert.True(provider.GetRequiredService<OdyseeItemLookup>().VerifiesScope);
        Assert.True(provider.GetRequiredService<RetentionRegistries>().IsScopeBound);
        Assert.True(provider.GetRequiredService<ChannelRegistries>().IsScopeBound);
        Assert.NotNull(provider.GetRequiredService<SlotAssignment>()); // M3 : résolu pour les canaux et la recherche
    }
}
