using System;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Adds subscription billing backed by Maxio. Settings are checked on first use rather than at startup, so
    /// that the rest of the application keeps working on machines without Maxio credentials.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        services.AddMemoryCache();
        services.AddTransient<MaxioRetryHandler>();
        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client => client.Timeout = TimeSpan.FromSeconds(30))
            // The default is the operating system's, about 20 seconds, which would leave no time for a retry.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) })
            .AddHttpMessageHandler<MaxioRetryHandler>()
            .RedactLoggedHeaders(new[] { "Authorization" });

        services.AddSingleton<KeyedLock>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
