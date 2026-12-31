using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Registers subscription billing backed by Maxio Advanced Billing.</summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));

        services.AddSingleton<KeyedLock>();
        services.AddSingleton<MaxioRequestThrottle>();
        services.AddTransient<MaxioReadRetryHandler>();
        services.AddTransient<MaxioThrottlingHandler>();

        services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds > 0 ? options.TimeoutSeconds : 30);
            })
            // The default HTTP client logging writes full URLs, which here include customer references.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioReadRetryHandler>()
            .AddHttpMessageHandler<MaxioThrottlingHandler>();

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
