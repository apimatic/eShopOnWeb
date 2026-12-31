using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Extensions;

public static class SubscriptionBillingServiceCollectionExtensions
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddTransient(_ => new MaxioRetryHandler());

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client => client.Timeout = TimeSpan.FromSeconds(30))
            // The default request logging would record query strings, which carry user identifiers.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioRetryHandler>();

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
