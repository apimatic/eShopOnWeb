using System;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ISubscriptionService"/>. Settings are validated on first use rather than at startup, so
    /// that a host without Maxio settings still serves everything else.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services)
    {
        services.AddOptions<MaxioOptions>().BindConfiguration(MaxioOptions.SectionName);
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();
        services.AddMemoryCache();
        services.AddTransient<MaxioRetryHandler>();

        services.AddHttpClient<IMaxioClient, MaxioClient>(client => client.Timeout = TimeSpan.FromSeconds(45))
            // The API never redirects; following one would only mask a wrong site or base address.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .AddHttpMessageHandler<MaxioRetryHandler>()
            // The default request logging writes full URLs, which contain user names. MaxioClient does its own logging.
            .RemoveAllLoggers();

        services.AddScoped<ISubscriberDirectory, IdentitySubscriberDirectory>();
        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();

        return services;
    }
}
