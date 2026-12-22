using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Maxio;

/// <summary>
/// DI registration for the Maxio (Advanced Billing) subscription integration.
/// </summary>
public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio options, HTTP client and subscription services.
    /// </summary>
    /// <remarks>
    /// Options are bound from the "Maxio" configuration section using the keys
    /// <c>ApiKey</c>, <c>Subdomain</c>, <c>ProductFamilyHandle</c> and <c>BaseUrl</c>.
    /// When a section value is missing, the corresponding environment variable
    /// (MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN, MAXIO_DEFAULT_PRODUCT_FAMILY, MAXIO_BASE_URL)
    /// is used as a fallback, so credentials never need to be committed anywhere.
    /// </remarks>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        if (configuration is null)
        {
            throw new ArgumentNullException(nameof(configuration));
        }

        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.PostConfigure<MaxioOptions>(options =>
        {
            options.ApiKey = Coalesce(options.ApiKey, Environment.GetEnvironmentVariable("MAXIO_API_KEY"));
            options.Subdomain = Coalesce(options.Subdomain, Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));
            options.ProductFamilyHandle = Coalesce(options.ProductFamilyHandle, Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY"));
            options.BaseUrl = Coalesce(options.BaseUrl, Environment.GetEnvironmentVariable("MAXIO_BASE_URL"));
        });

        services.AddHttpClient(MaxioClient.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddScoped<IMaxioClient, MaxioClient>();
        services.AddScoped<MaxioSubscriptionService>();

        return services;
    }

    private static string? Coalesce(string? configured, string? environmentVariable) =>
        !string.IsNullOrWhiteSpace(configured) ? configured : environmentVariable;
}