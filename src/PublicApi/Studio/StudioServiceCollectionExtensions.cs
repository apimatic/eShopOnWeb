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
    /// Registers the studio feature. Throws at startup, naming the keys, when a Mindbody credential is missing.
    /// The SDK client is a singleton: its options (and so the API key) are captured once, so a rotated API key
    /// needs a restart. The staff token is not: <see cref="MindbodyGateway"/> renews it before it expires.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MindbodySettings.Load(configuration);
        services.AddSingleton(settings);

        services.AddMindbodyPublicApiClient(options =>
            {
                options.ApiKey = settings.ApiKey;
                options.Timeout = TimeSpan.FromSeconds(8); // one attempt; the request budget bounds the whole call
                options.Retry = new RetryOptions { MaxRetries = 2 }; // reads only: writes pass MaxRetries = 0 per call
                if (settings.BaseUrl is not null)
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl; // verbatim
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5), // the client lives for the process: keep DNS fresh
            });

        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<StudioReference>();
        services.AddSingleton<StudioScheduleService>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioBookingService>();
        return services;
    }
}
