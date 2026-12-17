using System;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptionBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);
        var apiKey = FirstNonEmpty(section["ApiKey"], Environment.GetEnvironmentVariable("MAXIO_API_KEY"));
        var subdomain = FirstNonEmpty(section["Subdomain"], Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));
        var productFamilyHandle = FirstNonEmpty(section["ProductFamilyHandle"], Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY"));

        services.Configure<MaxioOptions>(options =>
        {
            options.ApiKey = apiKey;
            options.Subdomain = subdomain;
            options.ProductFamilyHandle = productFamilyHandle;
            options.BaseUrl = section["BaseUrl"];
        });

        services.AddSingleton<IMaxioBillingClient>(serviceProvider =>
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
            var httpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(30)
            };

            return new MaxioBillingClient(
                httpClient,
                serviceProvider.GetRequiredService<IOptionsMonitor<MaxioOptions>>(),
                serviceProvider.GetRequiredService<ILogger<MaxioBillingClient>>());
        });

        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionService>();
        return services;
    }

    private static string? FirstNonEmpty(string? configuredValue, string? environmentValue)
    {
        return !string.IsNullOrWhiteSpace(configuredValue) ? configuredValue : environmentValue;
    }
}
