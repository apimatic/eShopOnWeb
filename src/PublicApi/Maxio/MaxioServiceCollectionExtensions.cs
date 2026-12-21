using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Registration for the Maxio subscription billing integration.
/// </summary>
public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="MaxioOptions"/> from the "Maxio" configuration section and registers the typed
    /// <see cref="MaxioClient"/> and <see cref="MaxioBillingService"/>.
    /// <para>
    /// When a value is missing from configuration (for example, outside the Development environment where
    /// user-secrets are not loaded), the corresponding MAXIO_* environment variable is used as a fallback:
    /// MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN, MAXIO_DEFAULT_PRODUCT_FAMILY, MAXIO_BASE_URL, MAXIO_ENVIRONMENT.
    /// No credential values are ever stored in the repository.
    /// </para>
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        ApplyEnvironmentVariableFallbacks(configuration);

        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));

        services.AddHttpClient<MaxioClient>((serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<MaxioOptions>>().Value;

            // BaseUrl override wins; otherwise derive from subdomain + environment. Left unset when neither is
            // configured — MaxioClient.EnsureConfigured() then fails with a clear 503-mapped error instead.
            var baseAddress = options.ResolveBaseUrl();
            if (baseAddress is not null)
            {
                client.BaseAddress = baseAddress;
            }

            client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds > 0 ? options.TimeoutSeconds : 30);
        });

        services.AddScoped<MaxioBillingService>();

        return services;
    }

    /// <summary>
    /// Copies MAXIO_* environment variables into the Maxio configuration section when the section does not
    /// already provide a value, so the same build runs against different Maxio sites/catalogs without any
    /// value being committed to the repository.
    /// </summary>
    private static void ApplyEnvironmentVariableFallbacks(IConfiguration configuration)
    {
        void Map(string configKey, string environmentVariable)
        {
            if (string.IsNullOrWhiteSpace(configuration[configKey]))
            {
                var value = Environment.GetEnvironmentVariable(environmentVariable);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    configuration[configKey] = value;
                }
            }
        }

        Map("Maxio:ApiKey", "MAXIO_API_KEY");
        Map("Maxio:Subdomain", "MAXIO_SITE_SUBDOMAIN");
        Map("Maxio:ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY");
        Map("Maxio:BaseUrl", "MAXIO_BASE_URL");
        Map("Maxio:ApiEnvironment", "MAXIO_ENVIRONMENT");

        // Accept the friendlier "Maxio:Environment" key as an alias for "Maxio:ApiEnvironment".
        if (string.IsNullOrWhiteSpace(configuration["Maxio:ApiEnvironment"]) &&
            !string.IsNullOrWhiteSpace(configuration["Maxio:Environment"]))
        {
            configuration["Maxio:ApiEnvironment"] = configuration["Maxio:Environment"];
        }
    }
}