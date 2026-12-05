using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Mindbody client and the studio services. The settings come from the "Mindbody:" section and the
    /// host refuses to start when a required one is missing. The options are captured once, so a rotated credential
    /// takes effect at the next restart; the staff token itself is re-issued before it expires.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var options = StudioOptions.Load(configuration);
        services.AddSingleton(options);

        services.AddMindbodyPublicApiClient(o =>
            {
                o.ApiKey = options.ApiKey;
                // Per attempt; with one retry a read stays well inside the 25 s each endpoint allows itself.
                o.Timeout = TimeSpan.FromSeconds(8);
                o.Retry = new RetryOptions { MaxRetries = 1 };
                if (options.BaseUrl is not null) o.Server.Default.Production.BaseUrl = options.BaseUrl;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddMemoryCache();
        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<StudioDirectory>();
        services.AddScoped<StudioClientResolver>();
        services.AddScoped<StudioService>();
        return services;
    }
}
