using System;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionBillingRegistration
{
    private static readonly TimeSpan MaxioTimeout = TimeSpan.FromSeconds(30);

    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<MaxioSiteCache>();
        services.AddSingleton<MaxioConcurrencyLimiter>();
        services.AddTransient<MaxioConcurrencyHandler>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client => client.Timeout = MaxioTimeout)
            // The default request logging includes query strings, which here contain email addresses.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioConcurrencyHandler>();

        services.AddSingleton<KeyedAsyncLock>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        services.AddScoped<CurrentSubscriber>();

        return services;
    }
}
