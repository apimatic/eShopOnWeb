using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Environment variables the hosting platform supplies the Maxio settings under. They only fill a
    /// <c>Maxio:*</c> key that configuration (user-secrets, appsettings, <c>Maxio__*</c> variables) left blank.
    /// </summary>
    private static readonly (string Variable, Func<MaxioSettings, string?> Get, Action<MaxioSettings, string> Set)[] EnvironmentFallbacks =
    [
        ("MAXIO_API_KEY", s => s.ApiKey, (s, v) => s.ApiKey = v),
        ("MAXIO_SITE_SUBDOMAIN", s => s.Subdomain, (s, v) => s.Subdomain = v),
        ("MAXIO_DEFAULT_PRODUCT_FAMILY", s => s.ProductFamilyHandle, (s, v) => s.ProductFamilyHandle = v),
        ("MAXIO_ENVIRONMENT", s => s.Environment, (s, v) => s.Environment = v),
    ];

    /// <summary>
    /// Registers the Maxio Advanced Billing client and the subscription billing service. The host refuses to start
    /// when a required <c>Maxio:*</c> setting is missing (<c>ValidateOnStart</c>).
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Configure(settings => Populate(settings, configuration))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton<KeyedTurns>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        services.AddScoped<BillingCallerResolver>();

        // The SDK registers its client as a singleton and runs this callback once, when the client is first
        // resolved: a rotated API key takes effect after a process restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = new MaxioSettings();
                Populate(settings, configuration);
                ConfigureClient(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a long-lived singleton: recycle pooled connections so DNS changes are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        return services;
    }

    internal static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        options.BasicAuth = new BasicAuthCredentials
        {
            // Maxio: the username is the API key, the password is the literal "x".
            Username = settings.ApiKey ?? string.Empty,
            Password = "x",
        };

        options.Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
        var subdomain = settings.Subdomain?.Trim() ?? string.Empty;
        options.Server.Production.Us.Site = subdomain;
        options.Server.Production.Eu.Site = subdomain;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // Maxio:BaseUrl is an override used verbatim instead of the subdomain-derived address.
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
        }

        options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds); // per attempt
        // Request bodies carry customer PII (name, email): never log them. The SDK fills LoggerFactory from the
        // container, which also keeps the MAXIO_ADVANCED_BILLING_LOG variable from switching body logging on.
        options.Logging = new LoggingOptions
        {
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false,
        };
    }

    internal static void Populate(MaxioSettings settings, IConfiguration configuration)
    {
        configuration.GetSection(MaxioSettings.SectionName).Bind(settings);

        foreach (var (variable, get, set) in EnvironmentFallbacks)
        {
            if (!string.IsNullOrWhiteSpace(get(settings))) continue;
            var value = System.Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value)) set(settings, value.Trim());
        }
    }
}
