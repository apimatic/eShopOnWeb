using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Registers the Maxio Advanced Billing subscription-billing integration.
/// </summary>
public static class MaxioBillingServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // Bind exactly the four supported keys from the "Maxio" configuration section:
        // Maxio:ApiKey, Maxio:Subdomain, Maxio:ProductFamilyHandle and Maxio:BaseUrl.
        // No values are hard-coded — the same build runs against any Maxio site and catalog.
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));

        // Deployment fallback: when the Maxio: section is not populated (for example when
        // running without user-secrets), pick the values up from the process environment.
        // Only the variable names are referenced here; values are never persisted to disk.
        services.PostConfigure<MaxioOptions>(options =>
        {
            if (string.IsNullOrWhiteSpace(options.ApiKey))
            {
                options.ApiKey = Environment.GetEnvironmentVariable("MAXIO_API_KEY");
            }

            if (string.IsNullOrWhiteSpace(options.Subdomain))
            {
                options.Subdomain = Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN");
            }

            if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
            {
                options.ProductFamilyHandle = Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY");
            }
        });

        // Typed HttpClient for the Maxio API. Authentication (HTTP Basic: username = API key,
        // password = "x", per the Maxio OpenAPI specification) and the JSON accept header are
        // applied by MaxioBillingClient itself, so the client also works when constructed
        // directly (tests).
        services.AddHttpClient<IMaxioBillingClient, MaxioBillingClient>((serviceProvider, client) =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-MaxioBilling/1.0");
        });

        services.AddScoped<ISubscriberResolver, IdentitySubscriberResolver>();
        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();

        return services;
    }
}