using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Registers Maxio as the billing system. Missing settings do not stop the host: the rest of the shop keeps
    /// working and billing calls fail with a clear error.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddMemoryCache();
        services.AddSingleton<MaxioConcurrencyLimiter>();
        services.AddTransient<MaxioConcurrencyHandler>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                if (options.Validate().Count == 0)
                {
                    client.BaseAddress = options.GetBaseAddress();
                }
                client.Timeout = RequestTimeout;
            })
            .AddHttpMessageHandler<MaxioConcurrencyHandler>()
            // The default request logging would write customer references (e-mail addresses) from query strings.
            .RemoveAllLoggers();

        return services;
    }
}
