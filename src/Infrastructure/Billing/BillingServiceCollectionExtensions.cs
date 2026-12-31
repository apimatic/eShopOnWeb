using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing. Missing settings do not stop the application: only the
    /// subscription features report themselves unavailable.
    /// </summary>
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));

        services.AddTransient<MaxioRetryHandler>();
        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                client.BaseAddress = options.ResolveBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .AddHttpMessageHandler<MaxioRetryHandler>();

        services.AddSingleton<KeyedAsyncLock>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
