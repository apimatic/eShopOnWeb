using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Registers the Mindbody client and the studio services; throws at start-up when a setting is missing.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = StudioSettings.Load(configuration);
        services.AddSingleton(settings);

        services.AddMindbodyPublicApiClient(options =>
        {
            options.ApiKey = settings.ApiKey;
            // One attempt may not eat the whole request budget; the SDK resends only reads.
            options.Timeout = TimeSpan.FromSeconds(10);
            options.Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 1 };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl!;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<StudioGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}
