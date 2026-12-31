using System;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio. Missing settings do not stop the host from starting;
    /// only the subscription features report that they are unavailable.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);
        services.AddOptions<MaxioOptions>().Configure(options =>
        {
            options.ApiKey = section[nameof(MaxioOptions.ApiKey)];
            options.Subdomain = section[nameof(MaxioOptions.Subdomain)];
            options.ProductFamilyHandle = section[nameof(MaxioOptions.ProductFamilyHandle)];
            options.BaseUrl = section[nameof(MaxioOptions.BaseUrl)];
        });

        services.AddMemoryCache();
        services.AddTransient(_ => new MaxioRetryHandler());
        services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                if (options.TryGetBaseAddress(out var baseAddress))
                {
                    client.BaseAddress = baseAddress;
                }
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            // Maxio does not redirect API calls; following one could resend a write elsewhere.
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            // The built-in loggers print whole URLs, query strings included. The gateway logs its own calls.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioRetryHandler>();

        services.AddSingleton<KeyedLock>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
