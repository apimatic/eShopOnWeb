using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Registers the Mindbody SDK client (once, long-lived) and the studio services.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MindbodySettings.CONFIG_NAME).Get<MindbodySettings>() ?? new MindbodySettings();
        settings.EnsureValid(); // refuse to start rather than fail on the first booking

        services.AddSingleton(settings);

        services.AddMindbodyPublicApiClient(options =>
            {
                options.ApiKey = settings.ApiKey;
                // the one per-attempt bound; the whole call is bounded by the studio service deadline
                options.Timeout = TimeSpan.FromSeconds(8);
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl;
                }

                // request bodies carry personal details: never logged
                options.Logging = new LoggingOptions
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                // the client is a singleton: recycle pooled connections so DNS changes are picked up over weeks
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddScoped<StudioService>();
        return services;
    }
}
