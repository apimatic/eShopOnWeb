using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Registers the Mindbody client and the studio services; throws at startup when a setting is missing.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MindbodySettings.Load(configuration);
        services.AddSingleton(Options.Create(settings));

        services.AddMindbodyPublicApiClient(options =>
            {
                options.ApiKey = settings.ApiKey;
                // each attempt is short; the whole request is bounded by StudioHttp.Budget
                options.Timeout = TimeSpan.FromSeconds(8);
                options.Retry = new RetryOptions { MaxRetries = 1 };
                if (settings.BaseUrl is not null)
                {
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StudioGateway>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioService>();
        return services;
    }
}
