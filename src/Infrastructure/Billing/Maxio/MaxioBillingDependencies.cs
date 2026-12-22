using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Dependency injection wiring for the Maxio Advanced Billing integration.
/// Consumed by host projects that expose subscription billing (currently
/// src/PublicApi).
/// </summary>
public static class MaxioBillingDependencies
{
    /// <summary>
    /// Registers the Maxio options, API client and billing services.
    /// Missing configuration is tolerated at startup (hosts that do not use
    /// subscription billing must still start); it surfaces as a clear error
    /// the first time a Maxio operation is attempted.
    /// </summary>
    public static void ConfigureServices(IConfiguration configuration, IServiceCollection services)
    {
        if (configuration is null)
        {
            throw new ArgumentNullException(nameof(configuration));
        }

        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        // Bind the "Maxio" configuration section (Maxio:ApiKey, Maxio:Subdomain,
        // Maxio:ProductFamilyHandle, Maxio:BaseUrl — supplied via appsettings,
        // user-secrets or environment). The MAXIO_* environment variables act as
        // a bootstrap fallback when the section has no value for a key, so the
        // same build runs against different Maxio sites and catalogs.
        services.Configure<MaxioOptions>(options =>
        {
            configuration.GetSection(MaxioOptions.SectionName).Bind(options);

            options.ApiKey ??= Environment.GetEnvironmentVariable("MAXIO_API_KEY");
            options.Subdomain ??= Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN");
            options.ProductFamilyHandle ??= Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY");
        });

        // IHttpClientFactory-managed handler pipeline (DNS refresh, rotation).
        services.AddHttpClient(MaxioClient.HttpClientName);

        // The client is process-wide stateless plumbing; a single instance built
        // from a factory-created HttpClient keeps the billing service (a
        // singleton, because it coalesces concurrent subscribes) free of
        // captive scoped/transient dependencies.
        services.AddSingleton<IMaxioClient>(serviceProvider =>
        {
            var httpClientFactory = serviceProvider.GetRequiredService<IHttpClientFactory>();
            var httpClient = httpClientFactory.CreateClient(MaxioClient.HttpClientName);

            return new MaxioClient(
                httpClient,
                serviceProvider.GetRequiredService<IOptions<MaxioOptions>>(),
                serviceProvider.GetRequiredService<ILogger<MaxioClient>>());
        });

        services.AddSingleton<IMaxioBillingService, MaxioBillingService>();

        // The resolver depends on the scoped UserManager, so it is scoped and
        // resolved per request by the endpoints.
        services.AddScoped<IMaxioUserResolver, MaxioUserResolver>();
    }
}