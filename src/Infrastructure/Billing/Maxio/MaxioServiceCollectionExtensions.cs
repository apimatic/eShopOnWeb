using System;
using System.Collections.Generic;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt bound for a single Maxio HTTP request (the whole-call budget lives in the billing service).</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Maps the deployment's raw environment variables onto the <c>Maxio:</c> keys:
    /// <c>MAXIO_API_KEY</c> → <c>Maxio:ApiKey</c>, <c>MAXIO_SITE_SUBDOMAIN</c> → <c>Maxio:Subdomain</c>,
    /// <c>MAXIO_DEFAULT_PRODUCT_FAMILY</c> → <c>Maxio:ProductFamilyHandle</c>. Only variables that are set are mapped,
    /// so user-secrets / appsettings still apply when they are absent. Sources added later (e.g. <c>Maxio__ApiKey</c>
    /// environment variables, command line) keep precedence.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentVariables(this IConfigurationBuilder configuration)
    {
        var mapped = new Dictionary<string, string?>();
        Map("MAXIO_API_KEY", "ApiKey");
        Map("MAXIO_SITE_SUBDOMAIN", "Subdomain");
        Map("MAXIO_DEFAULT_PRODUCT_FAMILY", "ProductFamilyHandle");
        return configuration.AddInMemoryCollection(mapped);

        void Map(string variable, string key)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                mapped[$"{MaxioSettings.SectionName}:{key}"] = value;
            }
        }
    }

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing: validated <see cref="MaxioSettings"/>
    /// (the host refuses to start without them), the SDK client and <see cref="ISubscriptionBillingService"/>.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The SDK builds its options once, when the client is first resolved, and keeps them for the process
        // lifetime: a rotated API key takes effect after a restart. Settings are read from configuration here
        // (validated at startup by the options pipeline above).
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                Configure(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton holding one HttpClient: recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<KeyedTurns>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    internal static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey ?? string.Empty,
            Password = "x", // Maxio's documented constant password for API-key auth.
        };
        options.Environment = ServerEnvironment.Us;
        options.Timeout = AttemptTimeout;

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // Explicit override: used verbatim as the API base address.
            var baseUrl = settings.BaseUrl.Trim();
            options.Server.Production.Us.BaseUrl = baseUrl;
            options.Server.Production.Eu.BaseUrl = baseUrl;
        }
        else
        {
            var site = settings.Subdomain!.Trim();
            options.Server.Production.Us.Site = site;
            options.Server.Production.Eu.Site = site;
        }

        // Customer create requests carry names and e-mail addresses: request bodies are never logged.
        // LoggerFactory is filled from the container by AddMaxioAdvancedBillingClient, which also disarms the
        // MAXIO_ADVANCED_BILLING_LOG environment switch.
        options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
    }
}
