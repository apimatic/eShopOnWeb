using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // Missing settings do not stop the host: only the subscription endpoints need them.
        services.AddOptions<MaxioSettings>().Configure(settings =>
        {
            var section = configuration.GetSection(MaxioSettings.SectionName);
            settings.ApiKey = section[nameof(MaxioSettings.ApiKey)];
            settings.Subdomain = section[nameof(MaxioSettings.Subdomain)];
            settings.ProductFamilyHandle = section[nameof(MaxioSettings.ProductFamilyHandle)];
            settings.BaseUrl = section[nameof(MaxioSettings.BaseUrl)];
        });

        services.AddMemoryCache();
        services.AddSingleton<SubscriberLock>();
        services.AddTransient<MaxioRetryHandler>();
        services.AddHttpClient<MaxioClient>(MaxioClient.HttpClientName)
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(30))
            .AddHttpMessageHandler<MaxioRetryHandler>()
            // The default request logging would record query strings, which carry user identifiers.
            .RemoveAllLoggers();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }
}
