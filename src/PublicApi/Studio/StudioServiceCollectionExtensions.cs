using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    private const string HTTP_CLIENT = "MindbodyStudio";

    /// <summary>
    /// Registers the Mindbody client and the studio services. The settings are read once, here, so a
    /// rotated secret takes effect when the process restarts; the staff token itself renews while it runs.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, MindbodySettings settings)
    {
        services.AddSingleton(settings);
        services.TryAddSingleton(TimeProvider.System);

        services.AddHttpClient(HTTP_CLIENT, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // the client lives for the whole process: recycle connections so DNS changes are picked up
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(sp =>
        {
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = settings.ApiKey,
                Timeout = TimeSpan.FromSeconds(8),               // one attempt; StudioGateway.Budget bounds the whole call
                Retry = new RetryOptions { MaxRetries = 2 },     // the SDK never resends a POST on a 500, a reset or a timeout
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                // set explicitly so MINDBODY_PUBLIC_API_LOG cannot switch on body logging; bodies are never logged
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() },
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;
            return new MindbodyPublicApiClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HTTP_CLIENT), options);
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddSingleton<StudioStore>();
        services.AddScoped<StudioService>();
        return services;
    }
}
