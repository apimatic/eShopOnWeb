using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioRegistration
{
    /// <summary>
    /// Registers the MINDBODY SDK client and the studio services. The host refuses to start when a Mindbody
    /// credential is missing or blank (<see cref="MindbodySettings.Validate"/>), instead of failing on the first request.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MindbodySettings.Load(configuration);
        settings.Validate();

        services.Configure<MindbodySettings>(configuration.GetSection(MindbodySettings.SectionName));
        services.TryAddSingleton(TimeProvider.System);

        // The options are built once, when the client is first resolved: the API key is read at that moment and a
        // rotated key needs a restart. The staff username and password are read by the gateway on every token issue.
        services.AddMindbodyPublicApiClient(options =>
        {
            options.ApiKey = settings.ApiKey;
            // One attempt must fit well inside the request budget; the SDK never resends a POST on a 5xx or a timeout.
            options.Timeout = TimeSpan.FromSeconds(8);
            options.Retry = new RetryOptions { MaxRetries = 2 };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Default.Production.BaseUrl = settings.BaseUrl!;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            // the client is a singleton for weeks: recycle connections so DNS changes are picked up
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<StudioGateway>();
        services.AddSingleton<ClaimStore>();
        services.AddScoped<StudioService>();
        return services;
    }
}
