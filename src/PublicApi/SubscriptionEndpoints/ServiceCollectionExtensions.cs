using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and subscription services. Configuration comes from the
    /// Maxio section; the MAXIO_* environment variables are supported as fallbacks so the
    /// same build runs in a container or a local development environment.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Configure(options =>
            {
                options.ApiKey = FirstNonBlank(options.ApiKey, Environment.GetEnvironmentVariable("MAXIO_API_KEY")) ?? string.Empty;
                options.Subdomain = FirstNonBlank(options.Subdomain, Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN")) ?? string.Empty;
                options.ProductFamilyHandle = FirstNonBlank(options.ProductFamilyHandle, Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY")) ?? string.Empty;
                options.Environment = FirstNonBlank(options.Environment, Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT")) ?? "US";
            })
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.BaseUrl) || !string.IsNullOrWhiteSpace(o.Subdomain),
                "Maxio:Subdomain is required unless Maxio:BaseUrl is set.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .ValidateOnStart();

        services.AddHttpClient<IMaxioBillingClient, MaxioBillingClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
            client.BaseAddress = new Uri(MaxioBaseAddress.Resolve(options), UriKind.Absolute);
        });

        services.AddSingleton<SubscriptionMutationLocks>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }

    private static string? FirstNonBlank(string? configured, string? fallback) =>
        string.IsNullOrWhiteSpace(configured) ? fallback : configured;
}
