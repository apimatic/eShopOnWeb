using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    // Per-attempt timeout; the whole-call budget is enforced in MaxioSubscriptionService.
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            // Deployment convenience: fall back to the standard environment variables when a key is not configured.
            .PostConfigure(s =>
            {
                s.ApiKey = FirstNonBlank(s.ApiKey, Environment.GetEnvironmentVariable("MAXIO_API_KEY"));
                s.Subdomain = FirstNonBlank(s.Subdomain, Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));
                s.ProductFamilyHandle = FirstNonBlank(s.ProductFamilyHandle, Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY"));
            })
            .Validate(s => string.IsNullOrWhiteSpace(s.PaymentCollectionMethod)
                    || MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(s.PaymentCollectionMethod.Trim().ToLowerInvariant(), out _),
                "Maxio:PaymentCollectionMethod must be one of automatic, remittance, prepaid, invoice.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey) && !string.IsNullOrWhiteSpace(s.Subdomain) && !string.IsNullOrWhiteSpace(s.ProductFamilyHandle),
                "Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle must all be configured.")
            .ValidateOnStart(); // refuse to boot when a required Maxio:* key is missing/blank

        // Options are read once, when the singleton client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            // Resolved lazily; settings were already validated at startup.
            var settings = new MaxioSettings();
            configuration.GetSection(MaxioSettings.SectionName).Bind(settings);
            settings.ApiKey = FirstNonBlank(settings.ApiKey, Environment.GetEnvironmentVariable("MAXIO_API_KEY"));
            settings.Subdomain = FirstNonBlank(settings.Subdomain, Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));

            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Verbatim override, whichever environment is selected.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }

            options.Timeout = AttemptTimeout;
            options.Retry = new RetryOptions { MaxRetries = 2 }; // SDK only resends GETs (and 408/425/429/503)
            // Logging.LogRequestBody stays at its default (off): request bodies carry customer personal data.
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }

    private static string? FirstNonBlank(string? a, string? b) => string.IsNullOrWhiteSpace(a) ? b : a;
}
