using System;
using System.Net.Http;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    // Maxio serves at most this many calls per site concurrently; more are queued or refused with a 429.
    private const int MAX_CONCURRENT_CALLS = 4;

    /// <summary>
    /// Adds subscription billing backed by Maxio. Requires ASP.NET Core Identity to be registered.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddOptions<MaxioSettings>().BindConfiguration(MaxioSettings.CONFIG_NAME);
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client => client.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                MaxConnectionsPerServer = MAX_CONCURRENT_CALLS,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .RedactLoggedHeaders(new[] { "Authorization" })
            // One long-lived handler, so the connection limit holds; the pool itself recycles connections.
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        services.AddScoped<ISubscriberDirectory, SubscriberDirectory>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
