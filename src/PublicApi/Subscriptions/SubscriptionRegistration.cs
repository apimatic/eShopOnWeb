using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionRegistration
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection("Maxio"))
            .PostConfigure(options =>
            {
                // The sandbox's supplied environment variable names do not use
                // the standard .NET double-underscore configuration convention.
                options.ApiKey = Environment.GetEnvironmentVariable("MAXIO_API_KEY") ?? options.ApiKey;
                options.Subdomain = Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN") ?? options.Subdomain;
                options.ProductFamilyHandle = Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY") ?? options.ProductFamilyHandle;
            });
        services.AddHttpClient<IMaxioClient, MaxioClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddScoped<SubscriptionService>();
        return services;
    }
}
