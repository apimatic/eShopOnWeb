using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing, configured from the <c>Maxio:</c> section.
    /// The host refuses to start when a required setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        // The SDK's extension registers the client as a singleton and runs this callback once, on first resolve.
        // Settings are read from the (already validated) bound section at that point; a rotated API key therefore
        // takes effect on the next process restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client (and its HttpClient) live for the process; recycle pooled connections so DNS
                // changes on the provider side are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddMemoryCache();
        services.TryAddSingleton<KeyedConverger>();
        services.TryAddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    internal static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // There is no separate sandbox environment in the SDK: a sandbox is its own Maxio site (subdomain).
        options.Environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();   // verbatim override
        else
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();

        // HTTP Basic: the API key is the username and the password is the literal "x".
        // Always set in code, so the SDK never falls back to its own environment variables.
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };

        options.Timeout = settings.AttemptTimeout;           // per attempt; the per-request budget caps the total
        options.Retry = new RetryOptions { MaxRetries = 2 };  // defaults otherwise: POST is not resent on 5xx/transport faults

        // Request bodies carry personal data (name, e-mail): never log them. The DI extension assigns the
        // container's LoggerFactory, which also disarms the SDK's MAXIO_ADVANCED_BILLING_LOG override.
        options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
    }
}
