using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Adds subscription billing backed by Maxio. Missing settings do not stop the application from
    /// starting; only the subscription features report that they are unavailable.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SECTION_NAME));

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<SubscriptionRequestCoordinator>();
        services.AddSingleton<MaxioRequestGate>();
        services.AddTransient<MaxioConcurrencyHandler>();
        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .AddHttpMessageHandler<MaxioConcurrencyHandler>()
            // The default loggers write full URLs, which can contain email addresses.
            .RemoveAllLoggers();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
