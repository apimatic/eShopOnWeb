using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Adds subscription billing backed by Maxio. Missing settings do not stop the host: only the
    /// subscription features fail, so the rest of the shop keeps working without Maxio.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SectionName));
        services.AddSingleton<SubscriberLock>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        services.AddTransient<MaxioRetryHandler>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
                client.BaseAddress = settings.GetBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            // The default loggers write request URLs, which contain shopper e-mail addresses.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioRetryHandler>();

        return services;
    }
}
