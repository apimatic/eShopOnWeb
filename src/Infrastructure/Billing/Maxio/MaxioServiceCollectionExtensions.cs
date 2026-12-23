using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio. Missing settings do not stop the application;
    /// the billing operations report that they are not configured.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddMemoryCache();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        services.AddTransient<MaxioRetryHandler>(_ => new MaxioRetryHandler());
        services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>(client =>
                client.Timeout = TimeSpan.FromSeconds(30))
            .AddHttpMessageHandler<MaxioRetryHandler>()
            // The built-in request logging would write user references from query strings to the log.
            .RemoveAllLoggers();

        return services;
    }
}
