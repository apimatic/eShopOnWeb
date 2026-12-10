using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        // Throws (and so the host refuses to start) when a Mindbody setting is missing or blank.
        var settings = MindbodySettings.Load(configuration);
        services.AddSingleton(settings);
        services.AddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
            {
                options.ApiKey = settings.ApiKey;

                // One attempt must not eat the request budget; retries (reads only) stay inside it.
                options.Timeout = TimeSpan.FromSeconds(8);
                options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };

                // Request bodies carry personal data: never logged, whatever MINDBODY_PUBLIC_API_LOG says.
                options.Logging = new LoggingOptions { LogRequestBody = false };

                if (settings.BaseUrl is not null)
                {
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}
