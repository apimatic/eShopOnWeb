using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Adds subscription billing backed by Maxio. Settings are validated on first use rather than at
    /// startup, so that a host without Maxio settings can still serve everything else.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.CONFIG_NAME));
        services.AddMemoryCache();
        services.AddTransient<MaxioConcurrencyHandler>();
        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .AddHttpMessageHandler<MaxioConcurrencyHandler>()
            // The default loggers write full URLs, which can contain shoppers' email addresses.
            .RemoveAllLoggers();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
