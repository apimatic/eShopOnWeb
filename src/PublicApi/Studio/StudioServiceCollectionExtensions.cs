using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Mindbody SDK client and the studio services. Throws (so the host refuses to
    /// start) when a required <c>Mindbody:</c> setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MindbodySettings.Load(configuration);
        services.AddSingleton(settings);
        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
            {
                options.ApiKey = settings.ApiKey;
                if (settings.BaseUrl != null)
                {
                    // Used verbatim as the API's base address instead of the public one.
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl;
                }
                // The caller is a mobile app with its own patience: bound each attempt, keep retries few.
                // Writes are POSTs, which the SDK never resends on its own.
                options.Timeout = TimeSpan.FromSeconds(8);
                options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };
                // Request bodies carry addresses, birth dates and the staff password: never log them.
                options.Logging = new LoggingOptions
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioDirectory>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioService>();
        return services;
    }
}
