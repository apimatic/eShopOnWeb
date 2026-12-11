using System;
using System.Collections.Generic;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioBillingRegistration
{
    /// <summary>Per-attempt bound on a single Maxio HTTP attempt (the whole-call budget lives in the service).</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Maps the deployment's <c>MAXIO_*</c> environment variables onto the <c>Maxio:</c> configuration keys.
    /// Only variables that are present and non-blank are mapped; they take precedence over earlier sources
    /// (appsettings, user-secrets). Values never leave memory.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentVariables(this IConfigurationBuilder configuration)
    {
        var map = new Dictionary<string, string>
        {
            ["MAXIO_API_KEY"] = "Maxio:ApiKey",
            ["MAXIO_SITE_SUBDOMAIN"] = "Maxio:Subdomain",
            ["MAXIO_DEFAULT_PRODUCT_FAMILY"] = "Maxio:ProductFamilyHandle",
            ["MAXIO_ENVIRONMENT"] = "Maxio:Environment",
            ["MAXIO_BASE_URL"] = "Maxio:BaseUrl",
        };

        var values = new Dictionary<string, string?>();
        foreach (var (variable, key) in map)
        {
            var value = System.Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                values[key] = value;
            }
        }

        return values.Count == 0 ? configuration : configuration.AddInMemoryCollection(values);
    }

    /// <summary>
    /// Registers the Maxio Advanced Billing client and the subscription-billing capability. Settings are validated
    /// when the host starts, so a missing credential stops the app instead of failing the first request.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        services.TryAddSingleton(TimeProvider.System);
        services.AddMemoryCache();

        // The SDK registers its client as a singleton and runs this callback once, on first resolution. The callback
        // reads the same configuration the validated options were bound from (rotating the key needs a restart).
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            // The client is a long-lived singleton: recycle pooled connections so DNS changes are picked up.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<IBillingClaimStore, EfBillingClaimStore>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }

    internal static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Explicit credentials: the SDK's own MAXIO_ADVANCED_BILLING_BASIC_AUTH_* variables are not consulted.
        // Maxio Basic auth: user name = API key, password = "x".
        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey?.Trim() ?? string.Empty,
            Password = "x",
        };

        options.Timeout = AttemptTimeout;

        // Configure the server on the environment that is selected; the other environment's options are never read.
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
        var subdomain = settings.Subdomain?.Trim();
        if (settings.IsEu)
        {
            options.Environment = ServerEnvironment.Eu;
            if (!string.IsNullOrEmpty(subdomain)) options.Server.Production.Eu.Site = subdomain;
            if (baseUrl is not null) options.Server.Production.Eu.BaseUrl = baseUrl;
        }
        else
        {
            options.Environment = ServerEnvironment.Us;
            if (!string.IsNullOrEmpty(subdomain)) options.Server.Production.Us.Site = subdomain;
            if (baseUrl is not null) options.Server.Production.Us.BaseUrl = baseUrl;
        }

        // Request bodies carry customer PII (name, e-mail): Logging is deliberately left at its defaults, where
        // LogRequestBody is off. Do not enable it. LoggerFactory is filled from the container by
        // AddMaxioAdvancedBillingClient, which also keeps the MAXIO_ADVANCED_BILLING_LOG variable inert.
    }
}
