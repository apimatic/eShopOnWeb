using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing on Maxio. Missing settings don't stop the host from starting,
    /// because the rest of the store does not depend on billing; subscription calls fail instead.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SectionName));
        services.AddMemoryCache();
        services.AddHttpClient<MaxioApiClient>(client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddSingleton<SubscriberLock>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
