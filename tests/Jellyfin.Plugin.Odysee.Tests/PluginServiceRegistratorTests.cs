using System;
using System.Net.Http;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Jellyfin.Plugin.Odysee.Playback;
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

    [Fact]
    public void OdyseeServices_Resolve_FromTheContainer()
    {
        using var provider = Build();
        Assert.IsType<SdkProxyClient>(provider.GetRequiredService<IOdyseeCatalogApi>());
        Assert.IsType<LighthouseClient>(provider.GetRequiredService<IOdyseeTextSearchApi>());
        Assert.IsType<RssStreamLocator>(provider.GetRequiredService<IOdyseeStreamLocator>());
        Assert.NotNull(provider.GetRequiredService<CatalogListing>());
        Assert.NotNull(provider.GetRequiredService<IOdyseeStreamResolver>());
    }

    [Fact]
    public void Clients_AreSingletons_SoTheCircuitBreakerIsShared()
    {
        using var provider = Build();
        Assert.Same(provider.GetRequiredService<IOdyseeCatalogApi>(), provider.GetRequiredService<IOdyseeCatalogApi>());
        Assert.Same(provider.GetRequiredService<IOdyseeStreamLocator>(), provider.GetRequiredService<IOdyseeStreamLocator>());
    }
}
