using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Adds subscription billing with Maxio as the system of record. Missing settings do not stop
    /// the host; subscription requests fail with a clear error instead.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.CONFIG_NAME));
        services.AddTransient<MaxioConcurrencyHandler>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                if (options.TryGetBaseAddress(out var baseAddress))
                {
                    client.BaseAddress = baseAddress;
                }
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .AddHttpMessageHandler<MaxioConcurrencyHandler>()
            // The default request logging would write customer references (e-mails) from query strings.
            .RemoveAllLoggers();

        services.AddSingleton<SubscriberLock>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
