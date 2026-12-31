using System;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class SubscriptionBillingServiceCollectionExtensions
{
    /// <summary>
    /// Subscription billing backed by Maxio Advanced Billing. Requires ASP.NET Core Identity and
    /// IAppLogger to be registered. Missing settings don't stop the host from starting; the
    /// subscription endpoints report them when called.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SectionName));
        services.AddMemoryCache();

        services.AddTransient(_ => new MaxioRetryHandler());
        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .AddHttpMessageHandler<MaxioRetryHandler>()
            // The default loggers write full request URIs, which include customer references.
            .RemoveAllLoggers();

        services.AddSingleton<KeyedAsyncLock>();
        services.AddScoped<ISubscriberDirectory, IdentitySubscriberDirectory>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
