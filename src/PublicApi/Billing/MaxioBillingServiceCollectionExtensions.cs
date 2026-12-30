using System;
using System.Collections.Generic;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>
    /// The Maxio-issued environment variable names, mapped onto the <c>Maxio:</c> keys. Added as the LOWEST-priority
    /// configuration source, so user-secrets, <c>Maxio__*</c> environment variables and any other provider win.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> EnvironmentFallbacks = new Dictionary<string, string>
    {
        ["MAXIO_API_KEY"] = "Maxio:ApiKey",
        ["MAXIO_SITE_SUBDOMAIN"] = "Maxio:Subdomain",
        ["MAXIO_DEFAULT_PRODUCT_FAMILY"] = "Maxio:ProductFamilyHandle",
        ["MAXIO_ENVIRONMENT"] = "Maxio:Environment",
    };

    public static IConfigurationBuilder AddMaxioEnvironmentFallbacks(this IConfigurationBuilder configuration)
    {
        var data = new Dictionary<string, string?>();
        foreach (var (variable, key) in EnvironmentFallbacks)
        {
            var value = System.Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
                data[key] = value;
        }

        if (data.Count > 0)
            configuration.Sources.Insert(0, new MemoryConfigurationSource { InitialData = data });
        return configuration;
    }

    /// <summary>
    /// Registers the Maxio client (singleton, one pooled HTTP pipeline), the settings with start-up validation and the
    /// subscription billing service.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The configure callback runs once, when the client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton that never rotates its handler: recycle pooled connections so a DNS
                // change at the provider is picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<KeyedTurns>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        services.AddScoped<IBillingCustomerResolver, BillingCustomerResolver>();
        return services;
    }

    internal static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        options.Environment = settings.IsEuRegion ? ServerEnvironment.Eu : ServerEnvironment.Us;

        // HTTP Basic: the username is the site API key, the password is the literal "x".
        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey!.Trim(),
            Password = "x",
        };

        // Per-attempt bound; the whole-call budget is enforced by MaxioSubscriptionBillingService.
        options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);

        // Customer requests carry personal data: never log bodies. The DI extension assigns the host's
        // ILoggerFactory, which also disarms the SDK's own logging environment variable.
        options.Logging = options.Logging with { LogRequestBody = false };

        var baseUrl = settings.BaseUrl?.Trim();
        if (settings.IsEuRegion)
        {
            if (!string.IsNullOrEmpty(baseUrl))
                options.Server.Production.Eu.BaseUrl = baseUrl;
            else
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
        }
        else
        {
            if (!string.IsNullOrEmpty(baseUrl))
                options.Server.Production.Us.BaseUrl = baseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
        }
    }
}
