using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Adds subscription billing backed by Maxio, configured from the "Maxio" section. Settings are
    /// validated on first use, so the rest of the application still runs without them.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.CONFIG_NAME));
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        services.AddMemoryCache();
        services.AddTransient<MaxioRetryHandler>();
        services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>(client => client.Timeout = TimeSpan.FromSeconds(30))
            // The default loggers write full URLs, which here contain customers' email addresses.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioRetryHandler>();

        services.AddScoped<IUserEmailLookup, IdentityUserEmailLookup>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
