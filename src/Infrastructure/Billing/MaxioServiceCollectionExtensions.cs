using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<IKeyedLockProvider, KeyedLockProvider>();
        services.AddHttpClient<IMaxioBillingClient, MaxioBillingClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<IMaxioBillingService, MaxioBillingService>();
        return services;
    }

    public static void ApplyMaxioEnvironmentFallbacks(IConfiguration configuration)
    {
        SetIfMissing(configuration, $"{MaxioOptions.SectionName}:ApiKey", "MAXIO_API_KEY");
        SetIfMissing(configuration, $"{MaxioOptions.SectionName}:Subdomain", "MAXIO_SITE_SUBDOMAIN");
        SetIfMissing(configuration, $"{MaxioOptions.SectionName}:ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY");
        SetIfMissing(configuration, $"{MaxioOptions.SectionName}:BaseUrl", "MAXIO_BASE_URL");
    }

    private static void SetIfMissing(IConfiguration configuration, string key, string environmentVariable)
    {
        if (!string.IsNullOrWhiteSpace(configuration[key]))
        {
            return;
        }

        var value = Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            configuration[key] = value;
        }
    }
}
