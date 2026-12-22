using System;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Dependency injection registration for the Maxio Advanced Billing integration.
/// </summary>
public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio options (bound from the "Maxio" configuration section, with
    /// fallback to the MAXIO_API_KEY / MAXIO_SITE_SUBDOMAIN / MAXIO_DEFAULT_PRODUCT_FAMILY /
    /// MAXIO_ENVIRONMENT environment variables), the billing HTTP client (typed HttpClient
    /// with the Basic auth scheme from the OpenAPI specification: username = API key,
    /// password = "x"), and the subscription service.
    /// </summary>
    /// <remarks>
    /// Missing configuration does not fail startup: the client raises a
    /// <see cref="MaxioConfigurationException"/> when a Maxio call is actually attempted,
    /// so hosts that do not use the billing capability (and test hosts without credentials)
    /// still boot.
    /// </remarks>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));
        if (configuration is null) throw new ArgumentNullException(nameof(configuration));

        var options = new MaxioOptions();
        configuration.GetSection(MaxioOptions.SectionName).Bind(options);

        // Fall back to the environment variables that deliver the sandbox credentials when
        // the corresponding configuration values are not set.
        options.ApiKey = FirstSet(options.ApiKey, Environment.GetEnvironmentVariable("MAXIO_API_KEY"));
        options.Subdomain = FirstSet(options.Subdomain, Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));
        options.ProductFamilyHandle = FirstSet(options.ProductFamilyHandle, Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY"));
        options.Environment = FirstSet(options.Environment, Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT"));

        services.AddSingleton(options);
        services.AddSingleton<IOptions<MaxioOptions>>(Options.Create(options));

        services.AddHttpClient<MaxioBillingClient>((serviceProvider, client) =>
        {
            var resolved = serviceProvider.GetRequiredService<MaxioOptions>();

            if (resolved.TryResolveBaseUrl(out var baseUrl))
            {
                client.BaseAddress = baseUrl;
            }

            if (!string.IsNullOrWhiteSpace(resolved.ApiKey))
            {
                // Spec: securitySchemes.BasicAuth — "The username is a Maxio Chargify API key.
                // The password is x."
                var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{resolved.ApiKey}:x"));
                client.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
            }
        });

        services.AddTransient<IMaxioBillingClient>(serviceProvider => serviceProvider.GetRequiredService<MaxioBillingClient>());
        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();

        return services;
    }

    private static string? FirstSet(string? preferred, string? fallback)
        => string.IsNullOrWhiteSpace(preferred) ? fallback : preferred;
}