using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the studio features. The <c>Mindbody:</c> settings are validated here, so a host with a missing or
    /// blank value refuses to start instead of failing on the first booking.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MindbodySettings.Load(configuration);
        services.AddSingleton(settings);
        services.AddSingleton(TimeProvider.System);

        // The client is a singleton built once: a rotated key or base URL takes effect on restart.
        services.AddMindbodyPublicApiClient(options =>
            {
                options.ApiKey = settings.ApiKey;
                options.Timeout = TimeSpan.FromSeconds(8); // per attempt; the request's total budget is StudioService.Budget
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl; // verbatim
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client lives for the whole process: recycle connections so DNS changes are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<MindbodyApi>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioService>();
        return services;
    }
}
